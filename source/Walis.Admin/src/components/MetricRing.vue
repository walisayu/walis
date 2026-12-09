<script setup lang="ts">
defineProps<{ value: number; color?: string }>()
</script>

<template>
  <svg class="metric-ring" viewBox="0 0 48 48" aria-hidden="true">
    <circle cx="24" cy="24" r="19" fill="none" stroke="var(--line)" stroke-width="4" />
    <circle cx="24" cy="24" r="19" fill="none" :stroke="color || 'var(--accent)'" stroke-width="4"
      pathLength="100" stroke-dasharray="100" :stroke-dashoffset="100 - Math.max(0, Math.min(100, value))"
      stroke-linecap="round" transform="rotate(-90 24 24)" />
  </svg>
</template>
<style scoped>
.metric-ring { width: 3rem; height: 3rem; flex-shrink: 0; }
@media (prefers-reduced-motion: no-preference) {
  circle { transition: stroke-dashoffset .65s ease-out; }
}
</style>
