<script setup lang="ts">
import { ref, watchPostEffect } from 'vue'
import { useI18n } from 'vue-i18n'
import type { BuildStep } from '../types'

const props = defineProps<{ steps: { name: string; meta?: string; status: BuildStep['status'] }[] }>()
const { t } = useI18n()
const track = ref<HTMLElement>()
const states = {
  Succeeded: ['ok', 'cil-check-circle', '成功'],
  Failed: ['bad', 'cil-x-circle', '失敗'],
  Running: ['run', 'cil-reload', '執行中'],
  Pending: ['queue', 'cil-clock', '等待中'],
  Skipped: ['skip', 'cil-ban', '略過']
}

watchPostEffect(() => {
  const index = props.steps.findIndex(step => step.status === 'Running')
  const container = track.value
  const node = container?.querySelectorAll<HTMLElement>('.pl-node')[index]
  if (!container || !node || container.clientWidth === 0) return
  const offset = node.getBoundingClientRect().left - container.getBoundingClientRect().left
  if (offset >= 0 && offset + node.offsetWidth <= container.clientWidth) return
  container.scrollBy({
    left: offset - (container.clientWidth - node.offsetWidth) / 2,
    behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'instant' : 'smooth'
  })
})
</script>

<template>
  <div ref="track" class="pipeline" role="list">
    <template v-for="(step, i) in steps" :key="i">
      <span v-if="i" aria-hidden="true" class="pl-link"
        :class="{ live: step.status === 'Running', done: steps[i-1].status === 'Succeeded', fail: step.status === 'Failed' }" />
      <div class="pl-node" :class="states[step.status][0]" role="listitem">
        <span class="pl-dot" aria-hidden="true"><CIcon :icon="states[step.status][1]" /></span>
        <span class="pl-name">{{ step.name }}</span>
        <span class="pl-meta">{{ t(states[step.status][2]) }} {{ step.meta }}</span>
      </div>
    </template>
  </div>
</template>
