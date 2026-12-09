<script setup lang="ts">
defineProps<{ title: string; value: string; color: string }>()
</script>
<template>
  <article class="kpi h-100" :class="color">
    <div class="d-flex justify-content-between align-items-start gap-2">
      <div>
        <div class="k-label">{{ title }}</div>
        <div class="k-val">{{ value }}</div>
      </div>
      <slot name="action" />
    </div>
    <slot name="chart" />
  </article>
</template>
