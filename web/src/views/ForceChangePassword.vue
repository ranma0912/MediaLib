<script setup lang="ts">
import { ref } from 'vue'
import { useRouter } from 'vue-router'
import { api, ApiFailure } from '../api/client'
import { useAppStore } from '../stores/app'
import { startProgressHub } from '../hubs/progress'

const router = useRouter(), store = useAppStore()
const newPassword = ref(''), confirm = ref(''), error = ref(''), busy = ref(false)

async function submit() {
  if (newPassword.value.length < 12) { error.value = '新密码长度至少 12 位'; return }
  if (newPassword.value !== confirm.value) { error.value = '两次输入的新密码不一致'; return }
  busy.value = true; error.value = ''
  try {
    await api.post('/api/auth/force-change-password', { newPassword: newPassword.value })
    store.user.mustChangePassword = false
    store.notify('密码已修改，接下来请确认首次部署关键配置')
    startProgressHub()
    router.push('/setup-guide')
  } catch (e: any) {
    error.value = e instanceof ApiFailure ? e.message : (e?.message || '修改失败，请重试')
  } finally { busy.value = false }
}
</script>
<template>
  <form class="login-card" @submit.prevent="submit">
    <h1>首次登录 · 修改密码</h1>
    <p>出于安全考虑，首次登录后必须先设置自己的管理员密码</p>
    <label>新密码</label><input v-model="newPassword" type="password" autocomplete="new-password" />
    <label>确认新密码</label><input v-model="confirm" type="password" autocomplete="new-password" />
    <div v-if="error" class="banner error">{{ error }}</div>
    <button class="btn primary" :disabled="busy">{{ busy ? '保存中…' : '保存并进入系统' }}</button>
    <p class="small muted" style="margin-top:16px">密码至少 12 位，且不能与默认口令或用户名相同。</p>
  </form>
</template>
