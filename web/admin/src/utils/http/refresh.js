import axios from 'axios'
import { useAuthStore, useLiveStore } from '@/store'

let inflight = null

/** Rotates the HttpOnly refresh cookie once for all concurrent 401s; bypasses the interceptors to avoid recursion. */
export function refreshAccessToken({ reconnectLive = true } = {}) {
  if (inflight)
    return inflight
  const authStore = useAuthStore()
  inflight = axios
    .post(`${import.meta.env.VITE_AXIOS_BASE_URL}/auth/refresh`, {}, { timeout: 12000, withCredentials: true })
    .then(({ data }) => {
      if (data?.code !== 0 || !data.data?.accessToken)
        throw new Error(data?.message || 'refresh failed')
      authStore.setToken(data.data)
      if (reconnectLive)
        useLiveStore().reconnect()
      return data.data.accessToken
    })
    .catch((err) => {
      const status = err?.response?.status
      if (status === 401 || status === 403 || !err?.response)
        authStore.markInitialized()
      if (status === 401 || status === 403)
        authStore.resetToken()
      throw err
    })
    .finally(() => {
      inflight = null
    })
  return inflight
}
