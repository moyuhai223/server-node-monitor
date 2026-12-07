<template>
  <n-tooltip v-if="hardware?.os" trigger="manual" :show="open" :show-arrow="true">
    <template #trigger>
      <span class="inline-flex items-center gap-5 rounded-3 cursor-help" tabindex="0" role="img" :aria-label="details"
        @mouseenter="open = true" @mouseleave="open = false" @focus="open = true" @blur="open = false"
        @click="open = true" @keydown.esc="open = false">
        <span role="img" aria-hidden="true" class="text-18" :class="icons[hardware.osIcon] || 'i-mdi-monitor'" />
        <span v-if="withLabel">{{ hardware.os }}</span>
      </span>
    </template>
    <span style="white-space: pre-line">{{ details }}</span>
  </n-tooltip>
  <span v-else aria-label="系统未上报">—</span>
</template>
<script setup>
import { computed, ref } from 'vue'
import { NTooltip } from 'naive-ui'

const props = defineProps({ hardware: Object, withLabel: Boolean })
const open = ref(false)
// Literal classes let UnoCSS embed the same Simple Icons locally in the admin bundle.
const icons = {
  debian: 'i-simple-icons-debian',
  ubuntu: 'i-simple-icons-ubuntu',
  windows: 'i-simple-icons-windows',
  alpinelinux: 'i-simple-icons-alpinelinux',
  rockylinux: 'i-simple-icons-rockylinux',
  almalinux: 'i-simple-icons-almalinux',
  centos: 'i-simple-icons-centos',
  redhat: 'i-simple-icons-redhat',
  fedora: 'i-simple-icons-fedora',
  archlinux: 'i-simple-icons-archlinux',
  linuxmint: 'i-simple-icons-linuxmint',
  opensuse: 'i-simple-icons-opensuse',
  linux: 'i-simple-icons-linux',
}
const details = computed(() => {
  const h = props.hardware || {}
  return [`操作系统：${h.os || '未上报'}`, h.arch && `架构：${h.arch}`, h.kernel && `内核：${h.kernel}`].filter(Boolean).join('\n')
})
</script>
