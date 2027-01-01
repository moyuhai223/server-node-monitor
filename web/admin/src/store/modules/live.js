import axios from 'axios'
import { defineStore } from 'pinia'
import { markRaw } from 'vue'
import { RULE_NAMES } from '@/constants/snm'
import { createAdminHub } from '@/realtime/adminHub'
import { useAuthStore } from '@/store'

const HISTORY_POINTS = 60
const RETRY_DELAYS_MS = [2000, 5000, 10000, 30000, 60000]

function appendHistoryPoint(h, point) {
  for (const k of ['ts', 'cpu', 'mem', 'rx', 'tx']) {
    h[k].push(point[k])
    if (h[k].length > HISTORY_POINTS)
      h[k].splice(0, h[k].length - HISTORY_POINTS)
  }
  return h
}

async function fetchHubTicket() {
  const token = useAuthStore().accessToken
  if (!token)
    return ''
  try {
    const { data } = await axios.post(
      `${import.meta.env.VITE_AXIOS_BASE_URL}/auth/hub-ticket`,
      {},
      { timeout: 8000, headers: { Authorization: `Bearer ${token}` } },
    )
    const ticket = data?.data?.ticket
    if (typeof ticket === 'string' && ticket.startsWith('snmt_'))
      return ticket
  }
  catch {
    // Never surface the Axios request (it contains an Authorization header).
  }
  throw new Error('Admin hub ticket unavailable')
}

function num(v) {
  return typeof v === 'bigint' ? Number(v) : (typeof v === 'number' ? v : 0)
}

/** Normalises a live DTO (BigInt -> Number) so templates and charts can use plain arithmetic. */
function normalizeLive(l) {
  return {
    id: num(l.id),
    status: num(l.status),
    connected: !!l.connected,
    cpu: num(l.cpu),
    memUsedMb: num(l.memUsedMb),
    swapUsedMb: num(l.swapUsedMb),
    diskUsedMb: (l.diskUsedMb || []).map(num),
    rx: num(l.rx),
    tx: num(l.tx),
    load1: num(l.load1),
    up: num(l.up),
    lastSeen: num(l.lastSeen),
    remoteIp: l.remoteIp || '',
    tUsed: num(l.tUsed),
    tRx: num(l.tRx),
    tTx: num(l.tTx),
    seq: num(l.seq),
  }
}

export const useLiveStore = defineStore('live', {
  state: () => ({
    state: 'idle',
    nodes: {}, // id -> live dto (plain object keyed by id; shallow updates)
    history: {}, // id -> { ts:[], cpu:[], mem:[], rx:[], tx:[] } (mem = MB)
    lastServerTs: 0,
    alerts: [],
    nodesChangedTick: 0,
    _connection: null,
    _retryTimer: null,
    _retryCount: 0,
    _manualDisconnect: false,
  }),
  getters: {
    onlineCount: state => Object.values(state.nodes).filter(n => n.status === 1).length,
    offlineCount: state => Object.values(state.nodes).filter(n => n.status === 2).length,
  },
  actions: {
    _clearRetry() {
      if (this._retryTimer) {
        clearTimeout(this._retryTimer)
        this._retryTimer = null
      }
    },
    _scheduleRetry() {
      if (this._manualDisconnect || this._retryTimer || this._connection)
        return
      if (!useAuthStore().accessToken)
        return
      const delay = RETRY_DELAYS_MS[Math.min(this._retryCount, RETRY_DELAYS_MS.length - 1)]
      this._retryCount++
      this._retryTimer = setTimeout(() => {
        this._retryTimer = null
        this.connect()
      }, delay)
    },
    connect() {
      if (this._connection)
        return
      const authStore = useAuthStore()
      if (!authStore.accessToken)
        return
      this._manualDisconnect = false
      this._clearRetry()
      this.state = 'connecting'
      const conn = createAdminHub({
        getToken: fetchHubTicket,
        onSnapshot: s => this.applySnapshot(s),
        onBatch: b => this.applyBatch(b),
        onAlert: a => this.onAlert(a),
        onNodesChanged: () => { this.nodesChangedTick++ },
        onState: (s) => {
          this.state = s
          if (s === 'connected')
            this._retryCount = 0
        },
        onClose: () => {
          if (this._connection === conn)
            this._connection = null
          this._scheduleRetry()
        },
      })
      // Preserve identity for the stale-connection guard and startup retries.
      this._connection = markRaw(conn)
      conn.start()
        .then(() => {
          if (this._connection === conn) {
            this._retryCount = 0
            this.state = 'connected'
          }
        })
        .catch(() => {
          console.warn('Admin hub connection failed; retry scheduled')
          if (this._connection === conn) {
            this.state = 'disconnected'
            this._connection = null
          }
          this._scheduleRetry()
        })
    },
    async disconnect() {
      this._manualDisconnect = true
      this._clearRetry()
      this._retryCount = 0
      const conn = this._connection
      this._connection = null
      this.state = 'idle'
      if (conn) {
        try {
          await conn.stop()
        }
        catch { /* ignore */ }
      }
    },
    async reconnect() {
      await this.disconnect()
      this.connect()
    },
    applySnapshot(snapshot) {
      const nodes = {}
      for (const l of snapshot.nodes || []) {
        const live = normalizeLive(l)
        nodes[live.id] = live
      }
      this.nodes = nodes
      this.lastServerTs = num(snapshot.ts)
    },
    applyBatch(batch) {
      const ts = num(batch.ts)
      const nodes = { ...this.nodes }
      let history = null
      for (const l of batch.items || []) {
        const live = normalizeLive(l)
        nodes[live.id] = live
        if (live.status === 1) {
          history ||= { ...this.history }
          const existing = history[live.id] || { ts: [], cpu: [], mem: [], rx: [], tx: [] }
          history[live.id] = appendHistoryPoint(existing, { ts: live.lastSeen || ts, cpu: live.cpu, mem: live.memUsedMb, rx: live.rx, tx: live.tx })
        }
      }
      this.nodes = nodes
      if (history)
        this.history = history
      this.lastServerTs = ts
    },
    pushHistory(id, point) {
      const h = this.history[id] || { ts: [], cpu: [], mem: [], rx: [], tx: [] }
      appendHistoryPoint(h, point)
      this.history = { ...this.history, [id]: h }
    },
    /** Loads the server-side ring buffer for a node (detail page). */
    async ensureHistory(id) {
      if (!this._connection || this.state !== 'connected')
        return
      try {
        const h = await this._connection.invoke('GetHistory', Number(id))
        if (h) {
          this.history = {
            ...this.history,
            [id]: { ts: (h.ts || []).map(num), cpu: (h.cpu || []).map(num), mem: (h.mem || []).map(num), rx: (h.rx || []).map(num), tx: (h.tx || []).map(num) },
          }
        }
      }
      catch {
        console.warn('GetHistory failed')
      }
    },
    onAlert(a) {
      const alert = { ...a, id: num(a.id), nodeId: num(a.nodeId), rule: num(a.rule), status: num(a.status), severity: num(a.severity), ts: num(a.ts) }
      this.alerts = [alert, ...this.alerts].slice(0, 50)
      const resolved = alert.status === 2
      const fn = resolved ? 'success' : (alert.severity === 3 ? 'error' : 'warning')
      window.$notification?.[fn]({
        title: alert.title,
        content: alert.message,
        meta: RULE_NAMES[alert.rule] || '',
        duration: 8000,
      })
    },
  },
})
