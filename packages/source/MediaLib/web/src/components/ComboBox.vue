<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'

const props = defineProps<{
  modelValue: string
  options?: string[]
  type?: string
  placeholder?: string
  includeCurrent?: boolean
}>()
const emit = defineEmits<{ (e: 'update:modelValue', value: string): void }>()

const open = ref(false)
const root = ref<HTMLElement | null>(null)

// 当前值始终作为第一项展示（标注“当前”），其后为去重后的可用备选项
const allOptions = computed<string[]>(() => {
  const list: string[] = []
  const cur = props.modelValue ?? ''
  if (cur && props.includeCurrent !== false) list.push(cur)
  for (const o of props.options ?? []) {
    if (o && o !== cur && !list.includes(o)) list.push(o)
  }
  return list
})
const currentValue = computed(() => props.modelValue ?? '')

function choose(value: string) {
  emit('update:modelValue', value)
  open.value = false
}
function onDocMouseDown(e: MouseEvent) {
  if (root.value && !root.value.contains(e.target as Node)) open.value = false
}
onMounted(() => document.addEventListener('mousedown', onDocMouseDown))
onBeforeUnmount(() => document.removeEventListener('mousedown', onDocMouseDown))
</script>

<template>
  <div class="combo" ref="root">
    <input class="combo-input" :type="type || 'text'" :value="modelValue"
      @input="emit('update:modelValue', ($event.target as HTMLInputElement).value)"
      @click="open = true" :placeholder="placeholder" autocomplete="off" />
    <button v-if="allOptions.length" type="button" class="combo-toggle" tabindex="-1"
      :aria-expanded="open" @click.stop="open = !open">▾</button>
    <div v-if="open && allOptions.length" class="combo-menu">
      <div v-for="o in allOptions" :key="o" class="combo-option"
        :class="{ current: o === currentValue }" @mousedown.prevent="choose(o)">
        <span class="combo-value">{{ o }}</span>
        <span v-if="o === currentValue" class="combo-cur">当前</span>
      </div>
    </div>
  </div>
</template>
