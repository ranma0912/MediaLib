<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const logs = ref<any[]>([]), users = ref<any[]>([]), newUser = ref({ userName: '', password: '', role: 'R1', display: '' })
const logsPaging = usePaging(logs), usersPaging = usePaging(users)
const roleDrafts = ref<Record<number, string>>({})
const pwd = ref({ oldPassword: '', newPassword: '', confirm: '' }), savingPwd = ref(false)
async function load() {
  try {
    logs.value = await api.get('/api/audit?size=100000')
    users.value = await api.get('/api/roles')
    roleDrafts.value = Object.fromEntries(users.value.map(u => [u.id, u.role]))
  } catch (e) { store.error(e) }
}
async function createUser() {
  try { await api.post('/api/users', newUser.value); store.notify('用户已创建'); await load() } catch (e) { store.error(e) }
}
async function saveRoles() {
  try {
    let n = 0
    for (const u of users.value) {
      if (roleDrafts.value[u.id] && roleDrafts.value[u.id] !== u.role) {
        await api.put('/api/roles', { id: u.id, role: roleDrafts.value[u.id] }); n++
      }
    }
    store.notify(n ? `已保存 ${n} 项角色变更` : '角色无变更'); await load()
  } catch (e) { store.error(e) }
}
async function changePassword() {
  if (!pwd.value.newPassword) { store.notify('请输入新密码'); return }
  if (pwd.value.newPassword !== pwd.value.confirm) { store.notify('两次输入的新密码不一致'); return }
  savingPwd.value = true
  try {
    await api.post('/api/auth/change-password', { oldPassword: pwd.value.oldPassword, newPassword: pwd.value.newPassword })
    pwd.value = { oldPassword: '', newPassword: '', confirm: '' }
    store.notify('密码已修改'); await load()
  } catch (e) { store.error(e) } finally { savingPwd.value = false }
}
onMounted(load)
</script>
<template>
  <div>
    <h2 style="margin-top:0">认证、角色与审计 <span class="small muted">P-19 / FR-14</span></h2>
    <div class="card">
      <h3>用户与角色</h3>
      <div class="toolbar">
        <input v-model="newUser.userName" type="text" placeholder="用户名" />
        <input v-model="newUser.password" type="password" placeholder="初始密码" />
        <input v-model="newUser.display" type="text" placeholder="显示名" />
        <select v-model="newUser.role"><option value="R1">R1 只读</option><option value="R2">R2 匹配员</option><option value="R3">R3 整理执行</option><option value="R4">R4 管理员</option></select>
        <button class="btn primary" @click="createUser">创建用户</button>
      </div>
      <table><thead><tr><th>用户</th><th>显示名</th><th>角色</th></tr></thead><tbody>
        <tr v-for="u in usersPaging.paged.value" :key="u.id"><td>{{ u.user_name }}</td><td>{{ u.display_name }}</td><td><select v-model="roleDrafts[u.id]"><option value="R1">R1</option><option value="R2">R2</option><option value="R3">R3</option><option value="R4">R4</option></select></td></tr>
      </tbody></table>
      <Pager :total="usersPaging.total.value" v-model:page="usersPaging.page.value" v-model:page-size="usersPaging.pageSize.value" />
      <div class="toolbar" style="margin-top:10px"><button class="btn primary" @click="saveRoles">保存角色变更</button><span class="small muted">修改上表角色后点击保存生效。</span></div>
    </div>
    <div class="card">
      <h3>修改当前用户密码</h3>
      <div class="toolbar">
        <input v-model="pwd.oldPassword" type="password" placeholder="原密码" style="width:180px" />
        <input v-model="pwd.newPassword" type="password" placeholder="新密码" style="width:180px" />
        <input v-model="pwd.confirm" type="password" placeholder="确认新密码" style="width:180px" />
        <button class="btn primary" :disabled="savingPwd" @click="changePassword">{{ savingPwd ? '保存中…' : '保存密码' }}</button>
      </div>
      <div class="small muted">修改当前登录账户（{{ store.user.user }}）的密码，需先输入原密码。</div>
    </div>
    <div class="card">
      <h3>关键操作审计记录</h3>
      <div v-if="!logs.length" class="empty">暂无审计记录。</div>
      <table v-else><thead><tr><th>时间</th><th>用户</th><th>动作</th><th>对象</th><th>结果</th></tr></thead><tbody>
        <tr v-for="l in logsPaging.paged.value" :key="l.id"><td class="small">{{ l.at }}</td><td>{{ l.user }}</td><td>{{ l.action }}</td><td class="path small">{{ l.target }}</td><td><span class="tag" :class="l.result === '成功' ? 'ok' : 'warn'">{{ l.result }}</span></td></tr>
      </tbody></table>
      <Pager :total="logsPaging.total.value" v-model:page="logsPaging.page.value" v-model:page-size="logsPaging.pageSize.value" />
    </div>
  </div>
</template>
