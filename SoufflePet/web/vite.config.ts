// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { fileURLToPath, URL } from 'node:url'
import { defineConfig, type Plugin } from 'vite'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'
import { runRepoChecks } from './scripts/repo-checks'

/**
 * 构建期跑仓库结构检查（scripts/check-docs.mjs）：SPDX 头、命名空间对齐、禁用开关、
 * 字号工具类等约定都在这里变成构建失败，而不是只写在 AGENTS.md 里。
 * 检查很轻（只读文本），dev 启动也跑一次；违规直接抛错并打印明细。
 */
function repoChecks(): Plugin {
  return {
    name: 'soufflepet-repo-checks',
    apply: 'build',
    buildStart() {
      const result = runRepoChecks()
      if (result.ok) return
      this.error(result.output)
    },
  }
}

// 宿主的本地文件/大状态通道端口：运行时由 WebDevServer 经 SOUFFLE_LOCAL_PORT 传入实际监听端口，
// 独立执行 pnpm dev 时回退默认值。目标写 localhost 以匹配 HttpListener 的 localhost 前缀。
const localPort = process.env.SOUFFLE_LOCAL_PORT ?? '18923'
const localProxyTarget = `http://localhost:${localPort}`

// 产物写入宿主 wwwroot/app，由 LocalFileServer 以 /app/ 前缀提供。
// base 必须是 /app/，否则 WebView 里用 /app/index.html 打开页面时资源路径会落到站点根。
export default defineConfig({
  base: '/app/',
  plugins: [react(), tailwindcss(), repoChecks()],
  resolve: {
    alias: {
      '@': fileURLToPath(new URL('./src', import.meta.url)),
    },
  },
  build: {
    outDir: '../wwwroot/app',
    emptyOutDir: true,
    sourcemap: false,
    chunkSizeWarningLimit: 1600,
    rollupOptions: {
      output: {
        manualChunks: {
          markdown: [
            'react-markdown',
            'remark-gfm',
            'rehype-katex',
            'rehype-sanitize',
            'katex',
          ],
        },
      },
    },
  },
  server: {
    // 显式绑 IPv4 回环：WebView2 与截图脚本都访问 127.0.0.1:5173，
    // 默认的 localhost 在部分 Windows 机器上只监听 ::1。
    host: '127.0.0.1',
    port: 5173,
    strictPort: true,
    watch: {
      // 编辑工具在 Windows 上以「临时目录 + 原子替换」写文件，Vite 会误把 tmpdir 当源码监听并 EBUSY。
      ignored: ['**/*.tmpdir/**', '**/.tmp/**'],
    },
    proxy: {
      // --web-dev 时页面在 5173，宿主本地文件/大状态 token 在本实例的 LocalFileServer；
      // changeOrigin 把 Host 改成 localhost:端口，匹配 HttpListener 的 localhost 前缀。
      '/local-file': { target: localProxyTarget, changeOrigin: true },
      '/state': { target: localProxyTarget, changeOrigin: true },
    },
  },
})