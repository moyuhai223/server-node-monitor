<template>
  <n-space align="center" :size="4" :wrap="false">
    <n-tooltip v-if="active">
      <template #trigger><n-tag size="small" type="warning" :bordered="false">维护中</n-tag></template>
      截止 {{ formatDateTime(node.maintenance.until) }}{{ node.maintenance.reason ? ` · ${node.maintenance.reason}` : '' }}
    </n-tooltip>
    <n-button size="small" quaternary @click="open">维护</n-button>
  </n-space>
  <n-modal v-model:show="show" preset="card" title="节点维护" style="width: min(520px, calc(100vw - 32px))" :mask-closable="!busy" :closable="!busy">
    <n-alert type="info" :show-icon="false" class="mb-16">
      {{ node.publicName }}：维护期间继续采集与计费，暂停对外告警。到期自动恢复；已发出的通知无法撤回。
    </n-alert>
    <n-form label-placement="top">
      <n-form-item label="快捷时长">
        <n-select :value="duration" :options="durations" placeholder="自定义截止时间" @update:value="chooseDuration" />
      </n-form-item>
      <n-form-item label="维护截止时间（本地时间，最长30天）">
        <n-date-picker v-model:value="until" type="datetime" clearable class="w-full" @update:value="duration = null" />
      </n-form-item>
      <n-form-item label="维护说明（仅后台可见）">
        <n-input v-model:value="reason" type="textarea" maxlength="200" show-count :autosize="{ minRows: 2, maxRows: 4 }" placeholder="例如：系统更新、迁移或网络调整" />
      </n-form-item>
    </n-form>
    <n-space justify="end">
      <n-button v-if="active" type="warning" :disabled="busy" @click="save(true)">结束维护</n-button>
      <n-button :disabled="busy" @click="show = false">取消</n-button>
      <n-button type="primary" :loading="busy" @click="save(false)">{{ active ? '更新维护' : '开始维护' }}</n-button>
    </n-space>
  </n-modal>
</template>

<script setup>
import { useMaintenanceClock } from '@/composables/useMaintenanceClock'
import { formatDateTime } from '@/utils/format'
import api from '@/views/nodes/api'

const props = defineProps({ node: { type: Object, required: true } })
const emit = defineEmits(['saved'])
const now = useMaintenanceClock()
const active = computed(() => !!props.node.maintenance?.until && Date.parse(props.node.maintenance.until) > now.value)
const show = ref(false)
const busy = ref(false)
const until = ref(null)
const reason = ref('')
const duration = ref(null)
const durations = [30, 60, 240, 1440, 10080].map(value => ({ value, label: value < 60 ? `${value} 分钟` : value < 1440 ? `${value / 60} 小时` : `${value / 1440} 天` }))
function chooseDuration(minutes) {
  duration.value = minutes
  until.value = Date.now() + minutes * 60000
}
function open() {
  duration.value = active.value ? null : 60
  until.value = active.value ? Date.parse(props.node.maintenance.until) : Date.now() + 3600000
  reason.value = active.value ? (props.node.maintenance.reason || '') : ''
  show.value = true
}
async function save(end) {
  if (busy.value) return
  const current = Date.now()
  if (!end && (!Number.isFinite(until.value) || until.value <= current || until.value > current + 30 * 86400000)) {
    $message.warning('请选择未来30天以内的截止时间')
    return
  }
  busy.value = true
  try {
    const { data } = await api.maintenance(props.node.id, { until: end ? null : new Date(until.value).toISOString(), reason: end ? null : reason.value })
    emit('saved', data)
    show.value = false
    $message.success(end ? '已结束维护' : '维护设置已保存，到期自动恢复告警')
  }
  catch { /* HTTP interceptor displays the server error; keep edits available for retry. */ }
  finally { busy.value = false }
}
</script>
