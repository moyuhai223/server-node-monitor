import { defineStore } from 'pinia'
import api from '@/api'
import { useLiveStore, usePermissionStore, useRouterStore, useTabStore, useUserStore } from '@/store'

function clearLegacyTokenStorage() {
  try {
    window.localStorage.removeItem('snm_auth')
  }
  catch {
    // ignore storage errors in restricted contexts
  }
}

clearLegacyTokenStorage()

export const useAuthStore = defineStore('auth', {
  state: () => ({
    accessToken: undefined,
    initialized: false,
  }),
  actions: {
    setToken({ accessToken }) {
      this.accessToken = accessToken
      this.initialized = true
      clearLegacyTokenStorage()
    },
    markInitialized() {
      this.initialized = true
    },
    resetToken() {
      this.accessToken = undefined
      this.initialized = true
      clearLegacyTokenStorage()
    },
    toLogin() {
      const { router, route } = useRouterStore()
      router.replace({ path: '/login', query: route.query })
    },
    resetLoginState() {
      const { resetUser } = useUserStore()
      const { resetRouter } = useRouterStore()
      const { resetPermission, accessRoutes } = usePermissionStore()
      const { resetTabs } = useTabStore()
      useLiveStore().disconnect()
      resetRouter(accessRoutes)
      resetUser()
      resetPermission()
      resetTabs()
      this.resetToken()
    },
    async logout() {
      try {
        if (this.accessToken)
          await api.logout({})
      }
      catch {
        // best effort
      }
      this.resetLoginState()
      this.toLogin()
    },
  },
})
