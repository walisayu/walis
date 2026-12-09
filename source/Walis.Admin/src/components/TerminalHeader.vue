<script setup lang="ts">
import { useI18n } from 'vue-i18n'
const { t } = useI18n()
</script>
<template>
  <div class="term-h"><span class="lights" aria-hidden="true"><i /><i /><i /></span><span class="t-title">{{ t('建置輸出') }}</span></div>
</template>
