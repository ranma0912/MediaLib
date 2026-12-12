<script setup lang="ts">
import { computed } from 'vue'

const props = withDefaults(defineProps<{
  total: number
  page: number
  pageSize: number
  sizes?: number[]
  showSize?: boolean
}>(), { sizes: () => [10, 20, 50, 100, 200, 500], showSize: true })

const emit = defineEmits<{
  'update:page': [value: number]
  'update:pageSize': [value: number]
}>()

const pageCount = computed(() => Math.max(1, Math.ceil(props.total / props.pageSize)))
const from = computed(() => props.total === 0 ? 0 : (props.page - 1) * props.pageSize + 1)
const to = computed(() => Math.min(props.total, props.page * props.pageSize))

function go(p: number) {
  if (p >= 1 && p <= pageCount.value) emit('update:page', p)
}
function onSize(e: Event) {
  const v = Number((e.target as HTMLSelectElement).value)
  emit('update:pageSize', v)
  emit('update:page', 1)
}
</script>

<template>
  <div class="pager">
    <span class="pager-info">共 {{ total }} 条，显示 {{ from }}–{{ to }} 条，第 {{ page }} / {{ pageCount }} 页</span>
    <label v-if="showSize" class="pager-size">每页
      <select :value="pageSize" @change="onSize">
        <option v-for="n in sizes" :key="n" :value="n">{{ n }}</option>
      </select>
      条
    </label>
    <span class="pager-nav">
      <button class="btn" :disabled="page <= 1" @click="go(1)">首页</button>
      <button class="btn" :disabled="page <= 1" @click="go(page - 1)">上一页</button>
      <button class="btn" :disabled="page >= pageCount" @click="go(page + 1)">下一页</button>
      <button class="btn" :disabled="page >= pageCount" @click="go(pageCount)">末页</button>
    </span>
  </div>
</template>
