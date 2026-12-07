<script setup lang="ts">
import { DataTooltip } from '@/components/ui/data-tooltip'
import { getOSImage } from '@/utils/osImageHelper'

defineProps<{ os: string }>()
</script>

<template>
  <DataTooltip v-if="os" as="span" :content="`操作系统：${os}`" placement="bottom" content-class="w-max max-w-60">
    <img :src="getOSImage(os)" :alt="`操作系统：${os}`" tabindex="0" class="size-4 shrink-0 object-contain">
  </DataTooltip>
</template>
