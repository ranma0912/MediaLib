import { computed, ref, type Ref } from 'vue'

/** 空值（null/undefined/空字符串）统一排在末尾，不受升降序影响。 */
function compareValue(a: any, b: any): number {
  if (typeof a === 'number' && typeof b === 'number') return a - b
  return String(a).localeCompare(String(b), 'zh-CN', { numeric: true, sensitivity: 'base' })
}

/**
 * 点击列头排序：首次点击升序，再次点击降序，之后交替。
 * 不改动原数组；空值始终在末尾。用于本地已加载数据的列头排序。
 */
export function useTableSort<T>(source: Ref<T[]>) {
  const key = ref('')
  const dir = ref<'asc' | 'desc'>('asc')

  const sorted = computed(() => {
    const rows = source.value ?? []
    if (!key.value) return rows
    const k = key.value
    const sign = dir.value === 'asc' ? 1 : -1
    return [...rows].sort((a: any, b: any) => {
      const av = a?.[k], bv = b?.[k]
      const aEmpty = av == null || av === '', bEmpty = bv == null || bv === ''
      if (aEmpty && bEmpty) return 0
      if (aEmpty) return 1
      if (bEmpty) return -1
      return compareValue(av, bv) * sign
    })
  })

  function toggle(k: string) {
    if (key.value === k) dir.value = dir.value === 'asc' ? 'desc' : 'asc'
    else { key.value = k; dir.value = 'asc' }
  }

  /** 列头排序指示：未排序返回空串，升序 ▲，降序 ▼。 */
  function mark(k: string) {
    return key.value === k ? (dir.value === 'asc' ? ' ▲' : ' ▼') : ''
  }

  return { key, dir, sorted, toggle, mark }
}
