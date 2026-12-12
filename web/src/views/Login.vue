<script setup lang="ts">
import { ref } from 'vue'
import { useRouter, useRoute } from 'vue-router'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import { startProgressHub } from '../hubs/progress'

const router = useRouter(), route = useRoute(), store = useAppStore()
const userName = ref('admin'), password = ref(''), error = ref(''), busy = ref(false)
async function submit() {
  busy.value = true; error.value = ''
  try {
    await store.login(userName.value, password.value)
    router.push((route.query.redirect as string) || '/')
    startProgressHub()
  } catch (e: any) { error.value = e.message || '登录失败' }
  finally { busy.value = false }
}
</script>
<template>
  <form class="login-card" @submit.prevent="submit">
    <h1>▣ MediaLib</h1>
    <p>媒体文件管理工具 · 管理控制台</p>
    <label>用户名</label><input v-model="userName" type="text" autocomplete="username" />
    <label>密码</label><input v-model="password" type="password" autocomplete="current-password" />
    <div v-if="error" class="banner error">{{ error }}</div>
    <button class="btn primary" :disabled="busy">{{ busy ? '登录中…' : '登录' }}</button>
    <p class="small muted" style="margin-top:16px">默认账户 admin / MediaLib@2026（首次登录后请在「系统设置」中修改）</p>
  </form>
</template>
