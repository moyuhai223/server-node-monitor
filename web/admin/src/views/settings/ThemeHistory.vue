<template>
  <n-card :title="`${theme.name} · 版本历史`" style="width: min(640px, 94vw)" closable @close="emit('close')">
    <p class="mb-12">保留最近 5 个历史包。版本号相同时，请按归档时间和 SHA-256 区分。</p>
    <n-spin :show="loading">
      <n-empty v-if="!items.length && !loading" description="尚无覆盖安装前的版本" />
      <n-list v-else>
        <n-list-item v-for="item in items" :key="item.revision">
          <div>v{{ item.version }} · {{ new Date(item.archivedUtc).toLocaleString() }}</div>
          <small class="font-mono break-all">{{ item.revision }}</small>
          <template #suffix><n-button size="small" :disabled="loading" @click="restore(item)">回退到此版</n-button></template>
        </n-list-item>
      </n-list>
    </n-spin>
  </n-card>
</template>

<script setup>
import { request } from '@/utils'

const props = defineProps({ theme: { type: Object, required: true } })
const emit = defineEmits(['close', 'restored'])
const items = ref([])
const loading = ref(false)
const url = `/settings/themes/${props.theme.id}/history`
onMounted(async () => {
  loading.value = true
  try { items.value = (await request.get(url)).data }
  finally { loading.value = false }
})
function restore(item) {
  $dialog.confirm({ title: '回退主题版本', type: 'warning', content: `将「${props.theme.name}」回退到 v${item.version}（${item.revision.slice(0, 12)}）？当前版本会存入历史，启用状态和参数保持不变。`, async confirm() {
    loading.value = true
    try {
      await request.post(`${url}/${item.revision}/restore`)
      $message.success('主题版本已回退')
      emit('restored')
    }
    finally { loading.value = false }
  } })
}
</script>
