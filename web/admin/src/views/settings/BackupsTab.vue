<template>
  <BackupSchedule @download="item => download(item, { scheduled: true })" @script="item => download(item, { scheduled: true, script: true })" />
  <n-card title="数据库备份" size="small">
    <n-alert type="warning" title="备份含私密数据" :bordered="false">
      快照仅包含 SQLite 数据库，不含主题文件、配置文件或密钥文件。下载后请妥善保管；恢复需要停机操作，后台不会覆盖运行中的数据库。
    </n-alert>
    <n-space class="my-16" align="center">
      <n-button type="primary" :loading="creating" :disabled="items.length >= 10" @click="create">创建一致性快照</n-button>
      <n-button secondary :loading="loading" @click="load">刷新</n-button>
      <span>{{ items.length }} / 10 份 · 达到上限后请手动清理</span>
    </n-space>
    <n-empty v-if="!items.length && !loading" description="尚无手动备份" />
    <n-list v-else bordered>
      <n-list-item v-for="item in items" :key="item.id">
        <div>{{ new Date(item.createdUtc).toLocaleString() }} · {{ (item.bytes / 1048576).toFixed(2) }} MiB</div>
        <small class="font-mono opacity-60">{{ item.id }}</small>
        <div v-if="checks[item.id]" class="mt-4 text-12">数据库版本 {{ checks[item.id].schema }} · {{ checks[item.id].needsMigration ? '兼容，首次启动将迁移' : '与当前 Master 一致' }}。停服恢复前仍需完整校验。</div>
        <template #suffix>
          <n-space>
            <n-button size="small" @click="download(item)">下载</n-button>
            <n-button size="small" @click="inspect(item)">检查兼容性</n-button>
            <n-button size="small" @click="download(item, { script: true })">下载离线恢复脚本</n-button>
            <n-button size="small" type="error" secondary @click="remove(item)">删除</n-button>
          </n-space>
        </template>
      </n-list-item>
    </n-list>
  </n-card>
</template>

<script setup>
import { request } from '@/utils'
import BackupSchedule from './BackupSchedule.vue'

const url = '/system/backups'
const items = ref([])
const loading = ref(false)
const creating = ref(false)
const checks = ref({})
async function inspect(item) {
  checks.value[item.id] = (await request.get(`${url}/${item.id}/compatibility`)).data
}
async function load() {
  loading.value = true
  try { items.value = (await request.get(url)).data }
  finally { loading.value = false }
}
onMounted(load)
async function create() {
  creating.value = true
  try {
    await request.post(url, null, { timeout: 0 })
    await load()
    $message.success('数据库快照已创建并通过校验')
  }
  finally { creating.value = false }
}
async function download(item, { scheduled = false, script = false } = {}) {
  const target = `${url}/${scheduled ? 'scheduled/' : ''}${item.id}${script ? '/restore-script' : ''}`
  const blob = await request.get(target, { responseType: 'blob', timeout: 0 })
  const link = document.createElement('a')
  link.href = URL.createObjectURL(blob)
  link.download = script ? 'restore-master.sh' : `snm-${item.id}.db`
  link.click()
  setTimeout(() => URL.revokeObjectURL(link.href), 60000)
}
function remove(item) {
  $dialog.confirm({ title: '删除数据库备份', type: 'warning', content: `删除 ${new Date(item.createdUtc).toLocaleString()} 的快照？此操作不可撤销。`, async confirm() {
    await request.delete(`${url}/${item.id}`)
    await load()
  } })
}
</script>
