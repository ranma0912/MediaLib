import { createApp } from 'vue'
import { createPinia } from 'pinia'
import App from './App.vue'
import { router } from './router'
import './style.css'
import { startProgressHub } from './hubs/progress'
import { useAppStore } from './stores/app'

const app = createApp(App)
app.use(createPinia())
app.use(router)
app.mount('#app')

const store = useAppStore()
store.init().then(() => {
  if (store.user.authenticated && !store.user.mustChangePassword) startProgressHub()
})
