<template>
  <n-card size="small" title="探测历史 · 小时汇总">
    <n-space vertical>
      <n-space align="center">
        <n-select v-model:value="nodeId" filterable clearable placeholder="选择节点" :options="nodes" style="width: 200px" />
        <n-select v-model:value="days" :options="periods" style="width: 120px" />
        <n-button :disabled="!nodeId" :loading="loading" @click="load(1)">刷新</n-button>
      </n-space>
      <n-text depth="3">仅统计升级后的采样，约每分钟入库。时间按浏览器时区显示；同一小时内变更的线路分别列出。</n-text>
      <n-alert v-if="failed" type="warning">读取历史失败，请刷新重试。</n-alert>
      <n-data-table :columns="columns" :data="items" :loading="loading" :scroll-x="850" size="small">
        <template #empty>{{ nodeId ? '所选时段尚无已入库的采样' : '请选择节点' }}</template>
      </n-data-table>
      <n-space v-if="nodeId" align="center">
        <n-button size="small" :disabled="loading || page <= 1" @click="load(page - 1)">上一页</n-button>
        <span>第 {{ page }} 页</span>
        <n-button size="small" :disabled="loading || !more" @click="load(page + 1)">下一页</n-button>
      </n-space>
    </n-space>
  </n-card>
</template>

<script setup>
import { request } from '@/utils'

defineProps({ nodes: { type: Array, required: true } })
const nodeId = ref(null), days = ref(1), page = ref(1), more = ref(false)
const items = ref([]), loading = ref(false), failed = ref(false)
const periods = [1, 7, 30].map(value => ({ value, label: value === 1 ? '近 24 小时' : '近 ' + value + ' 天' }))
const columns = [
  { title: '小时', key: 'hour', width: 170, render: r => new Date(r.hour * 1000).toLocaleString() },
  { title: '线路 / 版本', key: 'name', render: r => r.name + ' · ' + r.revision.slice(0, 8) },
  { title: '方式', key: 'kind', render: r => r.kind === 0 ? 'ICMP' : 'TCP' },
  ...[['成功', 'success'], ['超时', 'timeout'], ['错误', 'error'], ['不支持', 'unsupported']].map(([title, key]) => ({ title, key, width: 65 })),
  { title: '平均延迟', key: 'avgMs', render: r => r.avgMs == null ? '—' : r.avgMs.toFixed(2) + ' ms' },
  { title: '失败率', key: 'failurePct', render: r => r.failurePct == null ? '—' : r.failurePct.toFixed(1) + '%' },
]
let latest = 0
async function load(next) {
  const id = ++latest
  items.value = []; more.value = false; page.value = next; failed.value = false
  loading.value = !!nodeId.value
  if (!nodeId.value) return
  try {
    const { data } = await request.get('/settings/probes/history/' + nodeId.value, { params: { days: days.value, page: next } })
    if (id === latest) { items.value = data.items; more.value = data.hasMore }
  }
  catch { if (id === latest) failed.value = true }
  finally { if (id === latest) loading.value = false }
}
watch([nodeId, days], () => load(1))
onBeforeUnmount(() => { latest++ })
</script>
