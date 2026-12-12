import { computed, ref, watch, type Ref } from 'vue'

/** 本地分页：传入完整数组，返回当前页切片与分页器所需的绑定值。 */
export function usePaging<T>(source: Ref<T[]>, initialSize = 20) {
  const page = ref(1)
  const pageSize = ref(initialSize)
  const total = computed(() => source.value?.length ?? 0)
  const pageCount = computed(() => Math.max(1, Math.ceil(total.value / pageSize.value)))
  const paged = computed(() => {
    const start = (page.value - 1) * pageSize.value
    return (source.value ?? []).slice(start, start + pageSize.value)
  })

  // 数据量变化（刷新/筛选）后，避免停留在越界页
  watch(total, () => { if (page.value > pageCount.value) page.value = pageCount.value })

  return { page, pageSize, total, pageCount, paged }
}
