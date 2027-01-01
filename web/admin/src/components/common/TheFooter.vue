<template>
  <footer class="f-c-c flex-wrap gap-x-8 gap-y-4 text-14 text-gray-500">
    <span>{{ brandName }}</span>
    <span v-if="version" data-app-version>v{{ version }}</span>
    <span aria-hidden="true">·</span>
    <a
      href="https://github.com/moyuhai223/server-node-monitor"
      target="_blank"
      rel="noopener noreferrer"
      class="inline-flex items-center gap-2 color-inherit hover:underline"
    >
      GitHub <i class="i-fe:external-link" aria-hidden="true" />
    </a>
  </footer>
</template>

<script setup>
import { useSystemStore } from '@/store'
import { brandName } from '@/utils/brand'

const systemStore = useSystemStore()
const version = computed(() => systemStore.info?.version || systemStore.version)
onMounted(() => systemStore.loadVersion())
</script>
