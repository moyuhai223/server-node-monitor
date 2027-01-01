<template>
  <div>
    <n-alert type="info" class="mb-12" :show-icon="false">
      当前大屏使用主题 <b>{{ activeTheme?.name || active }}</b>。上传同 ID 会升级原主题，保留选择和参数；已打开的大屏刷新即可加载新版。主题开发指南见仓库 <code>docs/THEMES.md</code>,打包命令 <code>scripts/pack-theme.sh</code>。
    </n-alert>
    <n-alert v-if="!allowUploads" type="warning" class="mb-12" :bordered="false">
      当前仅加载内置主题，已有上传文件仍保留。请配置独立的 SNM_ADMIN_ORIGIN 与 SNM_PUBLIC_BASE_URL 后再启用自定义主题。
    </n-alert>
    <n-alert v-else-if="!isolated" type="warning" class="mb-12" :bordered="false">
      已显式允许同源脚本。只上传已审核的主题，建议将大屏与后台分域部署。
    </n-alert>
    <n-grid :cols="4" :x-gap="12" :y-gap="12" responsive="screen" item-responsive>
      <n-gi v-for="t in items" :key="t.id" span="4 s:2 l:1">
        <n-card size="small" :class="{ 'ring-2 ring-primary': t.active }" hoverable>
          <div class="h-140 flex items-center justify-center overflow-hidden rounded-6 bg-gray-100 dark:bg-gray-800">
            <img v-if="t.preview" :src="t.preview" class="h-full w-full object-cover" alt="">
            <i v-else class="i-fe:layout text-40 opacity-30" />
          </div>
          <div class="mt-10 flex items-center justify-between">
            <span class="font-medium">{{ t.name }}</span>
            <n-space :size="4">
              <n-tag v-if="t.active" size="tiny" type="success" :bordered="false">
                使用中
              </n-tag>
              <n-tag v-if="t.overridesBuiltIn" size="tiny" :bordered="false">
                已覆盖内置版
              </n-tag>
              <n-tag v-if="t.builtIn" size="tiny" :bordered="false">
                内置
              </n-tag>
              <n-tag size="tiny" :bordered="false">
                v{{ t.version }}
              </n-tag>
            </n-space>
          </div>
          <div class="line-clamp-2 mt-4 h-36 text-12 opacity-60">
            {{ t.description || '—' }}
          </div>
          <div class="mt-4 text-11 opacity-40">
            {{ t.id }}<span v-if="t.author"> · {{ t.author }}</span> · SDK {{ t.sdk }}
          </div>
          <div class="mt-10 flex flex-wrap gap-6">
            <n-button size="small" type="primary" :disabled="t.active" @click="activate(t)">
              {{ t.active ? '使用中' : '启用' }}
            </n-button>
            <n-button size="small" tag="a" :href="t.url" target="_blank" rel="noopener noreferrer">
              预览
            </n-button>
            <n-button v-if="allowUploads" size="small" @click="historyTheme = t">
              版本历史
            </n-button>
            <n-button v-if="!t.builtIn" size="small" type="error" quaternary @click="remove(t)">
              {{ t.overridesBuiltIn ? '恢复内置版' : '删除' }}
            </n-button>
          </div>
        </n-card>
      </n-gi>
      <n-gi v-if="allowUploads" span="4 s:2 l:1">
        <n-upload accept=".zip" :show-file-list="false" :custom-request="upload" class="h-full">
          <n-upload-dragger class="h-full min-h-280 f-c-c flex-col">
            <i class="i-fe:upload-cloud text-36 opacity-40" />
            <div class="mt-8">
              上传主题包 (.zip)
            </div>
            <div class="mt-4 text-12 opacity-50">
              包内须含 theme.json；同 ID 直接升级，无需先删除或重新启用
            </div>
            <n-spin v-if="uploading" size="small" class="mt-8" />
          </n-upload-dragger>
        </n-upload>
      </n-gi>
    </n-grid>

    <n-modal :show="!!historyTheme" @update:show="v => { if (!v) historyTheme = null }">
      <ThemeHistory v-if="historyTheme" :key="historyTheme.id" :theme="historyTheme" @close="historyTheme = null" @restored="refreshAfterRestore" />
    </n-modal>
    <n-card title="主题参数" size="small" class="mt-16 max-w-760">
      <template #header-extra>
        <span class="text-12 opacity-50">JSON 对象,由主题自行解释(默认主题支持 accent / columns / showClock / showFooter)</span>
      </template>
      <n-input v-model:value="optionsText" type="textarea" :autosize="{ minRows: 3, maxRows: 10 }" placeholder="{ &quot;accent&quot;: &quot;#2f80ed&quot;, &quot;columns&quot;: 340 }" class="font-mono" />
      <n-space class="mt-12">
        <n-button type="primary" :loading="saving" @click="saveOptions">
          保存参数
        </n-button>
        <n-button quaternary @click="optionsText = ''">
          清空
        </n-button>
      </n-space>
    </n-card>
  </div>
</template>

<script setup>
import { request } from '@/utils'
import ThemeHistory from './ThemeHistory.vue'

const allowUploads = ref(false)
const isolated = ref(false)
const historyTheme = ref(null)
const items = ref([])
async function refreshAfterRestore() {
  historyTheme.value = null
  items.value = (await request.get('/settings/themes')).data.items
}

const active = ref('default')
const optionsText = ref('')
const uploading = ref(false)
const saving = ref(false)
const activeTheme = computed(() => items.value.find(t => t.active))

async function load() {
  const { data } = await request.get('/settings/themes')
  allowUploads.value = data.allowUploads === true
  isolated.value = data.isolated === true
  items.value = data.items
  active.value = data.active
  const s = await request.get('/settings')
  optionsText.value = s.data.site.themeOptions || ''
}
onMounted(load)

async function activate(t) {
  await request.patch('/settings', { site: { theme: t.id } })
  $message.success(`已切换到主题「${t.name}」`)
  load()
}
function remove(t) {
  $dialog.confirm({ title: t.overridesBuiltIn ? '恢复内置版' : '删除主题', type: 'warning', content: t.overridesBuiltIn ? `移除「${t.name}」的上传版本并恢复内置版？当前主题选择和参数不变。` : `确定删除主题「${t.name}」？正在使用时会回退到默认主题。`, async confirm() {
    await request.delete(`/settings/themes/${t.id}`)
    $message.success(t.overridesBuiltIn ? '已恢复内置版' : '已删除')
    load()
  } })
}
async function upload({ file, onFinish, onError }) {
  uploading.value = true
  try {
    const fd = new FormData()
    fd.append('file', file.file)
    const { data } = await request.post('/settings/themes', fd, { headers: { 'Content-Type': 'multipart/form-data' }, timeout: 120000 })
    $message.success(`主题「${data.name}」v${data.version} 已安装${data.active ? '，当前使用中' : ''}`)
    onFinish()
    load()
  }
  catch (e) {
    console.error(e)
    onError()
  }
  finally {
    uploading.value = false
  }
}
async function saveOptions() {
  const text = optionsText.value.trim()
  if (text) {
    try {
      JSON.parse(text)
    }
    catch {
      return $message.error('不是合法的 JSON')
    }
  }
  saving.value = true
  try {
    await request.patch('/settings', { site: { themeOptions: text } })
    $message.success('已保存,大屏会自动应用')
  }
  finally {
    saving.value = false
  }
}
</script>
