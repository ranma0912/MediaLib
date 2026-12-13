<script setup lang="ts">
import { computed } from 'vue'

// 每页行数固定为 30，不在界面提供“每页条数”配置入口。
const props = defineProps<{
  total: number
  page: number
  pageSize: number
}>()

const emit = defineEmits<{
  'update:page': [value: number]
}>()

const pageCount = computed(() => Math.max(1, Math.ceil(props.total / props.pageSize)))
const from = computed(() => props.total === 0 ? 0 : (props.page - 1) * props.pageSize + 1)
const to = computed(() => Math.min(props.total, props.page * props.pageSize))

function go(p: number) {
  if (p >= 1 && p <= pageCount.value) emit('update:page', p)
}
</script>

<template>
  <div class="pager">
    <span class="pager-info">共 {{ total }} 条，显示 {{ from }}–{{ to }} 条，第 {{ page }} / {{ pageCount }} 页</span>
    <span class="pager-nav">
      <button class="btn" :disabled="page <= 1" @click="go(1)">首页</button>
      <button class="btn" :disabled="page <= 1" @click="go(page - 1)">上一页</button>
      <button class="btn" :disabled="page >= pageCount" @click="go(page + 1)">下一页</button>
      <button class="btn" :disabled="page >= pageCount" @click="go(pageCount)">末页</button>
    </span>
  </div>
</template>
