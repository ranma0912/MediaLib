<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { useRouter, useRoute } from 'vue-router'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import { startProgressHub } from '../hubs/progress'

const router = useRouter(), route = useRoute(), store = useAppStore()
const userName = ref('admin'), password = ref(''), captcha = ref(''), error = ref(''), busy = ref(false)
const credential = ref<{ available: boolean; path: string } | null>(null)
const captchaSrc = ref('')
function refreshCaptcha() { captchaSrc.value = `/api/auth/captcha?t=${Date.now()}` }
onMounted(async () => {
  refreshCaptcha()
  try { credential.value = await api.get('/api/auth/initial-credential') } catch { /* 提示不可用时静默 */ }
})
async function submit() {
  busy.value = true; error.value = ''
  try {
    await store.login(userName.value, password.value, captcha.value)
    router.push((route.query.redirect as string) || '/')
    startProgressHub()
  } catch (e: any) {
    error.value = e.message || '登录失败'
    captcha.value = ''
    refreshCaptcha()
  } finally { busy.value = false }
}
</script>
<template>
  <form class="login-card" @submit.prevent="submit">
    <h1><img class="login-mark" src="/bw.ico" alt="MediaLib" /> MediaLib</h1>
    <p>媒体文件管理工具 · 管理控制台</p>
    <label>用户名</label><input v-model="userName" type="text" autocomplete="username" />
    <label>密码</label><input v-model="password" type="password" autocomplete="current-password" />
    <label>验证码</label>
    <div class="captcha-row">
      <input v-model="captcha" type="text" autocomplete="off" placeholder="请输入图中四个汉字" maxlength="4" />
      <img :src="captchaSrc" alt="验证码，点击刷新" title="点击刷新验证码" @click="refreshCaptcha" />
    </div>
    <div v-if="error" class="banner error">{{ error }}</div>
    <button class="btn primary" :disabled="busy">{{ busy ? '登录中…' : '登录' }}</button>
    <p v-if="credential?.available" class="banner" style="background:var(--panel);color:var(--muted);margin-top:16px">
      首次启动已生成随机初始管理员密码。请在服务器本地查看应用目录下的 <code>{{ credential.path }}</code>；出于安全考虑，本页面不显示密码。
    </p>
  </form>
</template>
