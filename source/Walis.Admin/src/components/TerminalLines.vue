<script setup lang="ts">
import { computed } from 'vue'
const props = defineProps<{ log: string }>()
const lines = computed(() => props.log.split('\n').map(text => {
  const timestamp = text.match(/^(?:\[?\d{4}-\d{2}-\d{2}[T ]|\[?)\d{2}:\d{2}:\d{2}(?:[.,]\d+)?Z?\]?\s*/)?.[0] ?? ''
  const message = text.slice(timestamp.length)
  let tone = ''
  if (/^\s*\[?(error|err|fatal|fail(?:ed)?)\b/i.test(message)) tone = 'err'
  else if (/^\s*\[?warn(?:ing)?\b/i.test(message)) tone = 'wrn'
  else if (/^\s*\[?(ok|success|succeeded)\b/i.test(message)) tone = 'okk'
  else if (/^\s*[$+] /.test(message)) tone = 'cmd'
  return { timestamp, message, tone }
}))
</script>
<template>
  <code><template v-for="(line, i) in lines" :key="i"><span v-if="line.timestamp" class="ts">{{ line.timestamp }}</span><span :class="line.tone">{{ line.message }}</span>{{ i + 1 < lines.length ? '\n' : '' }}</template></code>
</template>
