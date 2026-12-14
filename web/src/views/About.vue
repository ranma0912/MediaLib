<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { api } from '../api/client'
const info = ref<any>(null)
onMounted(async () => { info.value = await api.get('/api/about') })
</script>
<template>
  <div>
    <h2 style="margin-top:0">关于 / 制作人员</h2>
    <div class="card" v-if="info">
      <h3>{{ info.product }}</h3>
      <div class="kv">
        <div class="k">版本号</div><div><strong>{{ info.version }}</strong><span v-if="info.edition"> · {{ info.edition }}</span></div>
        <div class="k">构建日期</div><div>{{ info.buildDate || '—' }}</div>
        <div class="k">版本说明</div><div><a v-if="info.releaseNoteUrl" :href="info.releaseNoteUrl" target="_blank" rel="noopener">{{ info.releaseNote || '查看发布说明' }}</a><span v-else class="muted">—</span></div>
        <div class="k">架构</div><div>纯 B/S：浏览器 + ASP.NET Core 后台服务，无本地客户端或代理</div>
        <div class="k">数据声明</div><div><strong>{{ info.statement }}</strong> <a :href="info.logoLink" target="_blank">TMDB</a></div>
        <div class="k">产品边界</div><div><span class="tag" v-for="r in info.rules" :key="r">{{ r }}</span></div>
        <div class="k">数据来源</div><div>TMDB API、AniDB HTTP/UDP API（遵守客户端注册、限流与缓存要求，不解析网页 HTML）</div>
      </div>
    </div>
  </div>
</template>
