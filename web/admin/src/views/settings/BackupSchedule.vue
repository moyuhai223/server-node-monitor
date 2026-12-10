<template>
  <n-card title="定时备份" size="small" class="mb-16">
    <n-form v-if="policy" label-placement="left" label-width="110" class="max-w-640">
      <n-form-item label="启用每日备份"><n-switch v-model:value="policy.autoEnabled" /></n-form-item>
      <n-form-item label="执行时间"><n-input-number v-model:value="policy.hour" :min="0" :max="23" /><span class="ml-8">点整 · {{ zone }}</span></n-form-item>
      <n-form-item label="保留份数"><n-input-number v-model:value="policy.keep" :min="1" :max="30" /><span class="ml-8">仅清理自动快照</span></n-form-item>
      <n-button type="primary" :loading="saving" @click="save">保存备份计划</n-button>
    </n-form>
    <p class="my-12">错过执行时间会补做当天的备份。失败后每 30 分钟重试；可在通知渠道中订阅「定时备份失败」。</p>
    <n-alert v-if="status.lastError" type="warning" class="mb-12">{{ status.lastError }} 下次重试不早于 {{ time(status.retryUtc) }}。</n-alert>
    <n-space align="center" class="mb-12">
      <span>最近尝试：{{ time(status.lastAttemptUtc) }} · 最近成功：{{ time(status.lastSuccessUtc) }}</span>
      <n-button size="small" :loading="loading" @click="refresh">刷新定时备份</n-button>
    </n-space>
    <n-empty v-if="!items.length" :description="listUnavailable ? '无法读取自动备份目录' : '尚无自动备份'" />
    <n-list v-else bordered>
      <n-list-item v-for="item in items" :key="item.id">
        {{ item.id }} · {{ (item.bytes / 1048576).toFixed(2) }} MiB
        <template #suffix><n-button size="small" @click="emit('download', item)">下载自动备份</n-button></template>
      </n-list-item>
    </n-list>
  </n-card>
</template>

<script setup>
import { request } from '@/utils'

const emit = defineEmits(['download'])
const policy = ref(null)
const zone = ref('')
const items = ref([])
const status = ref({})
const saving = ref(false)
const loading = ref(false)
const listUnavailable = ref(false)
const time = value => value ? new Date(value).toLocaleString() : '—'
async function refresh() {
  loading.value = true
  try {
    status.value = (await request.get('/system/backups/schedule/status')).data
    try {
      items.value = (await request.get('/system/backups/scheduled')).data
      listUnavailable.value = false
    }
    catch { items.value = []; listUnavailable.value = true }
  }
  finally { loading.value = false }
}
onMounted(async () => {
  const { data } = await request.get('/settings')
  policy.value = { ...data.backup }
  zone.value = data.site.timeZone
  await refresh()
})
async function save() {
  saving.value = true
  try {
    const { data } = await request.patch('/settings', { backup: policy.value })
    policy.value = { ...data.backup }
    $message.success('备份计划已保存')
    await refresh()
  }
  finally { saving.value = false }
}
</script>
