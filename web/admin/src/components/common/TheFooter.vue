<template>
  <footer class="f-c-c flex-wrap gap-x-8 gap-y-4 text-14 text-gray-500">
    <a
      href="https://github.com/moyuhai223/server-node-monitor"
      target="_blank"
      rel="noopener noreferrer"
      class="color-inherit hover:underline"
    >
      {{ brandName }}
    </a>
    <span v-if="version" data-app-version>v{{ version }}</span>
  </footer>
</template>

<script setup>
import { useSystemStore } from '@/store'
import { brandName } from '@/utils/brand'

const systemStore = useSystemStore()
const version = computed(() => systemStore.info?.version || systemStore.version)
onMounted(() => systemStore.loadVersion())
</script>
