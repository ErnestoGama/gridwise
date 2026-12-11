import { createRouter, createWebHistory } from 'vue-router'

import { useSessionStore } from '@/stores/session'
import AlertDetailView from '@/views/AlertDetailView.vue'
import AlertsView from '@/views/AlertsView.vue'
import BuildingDetailView from '@/views/BuildingDetailView.vue'
import BuildingScenariosView from '@/views/BuildingScenariosView.vue'
import BuildingsView from '@/views/BuildingsView.vue'
import CostReportView from '@/views/CostReportView.vue'
import LiveDashboardView from '@/views/LiveDashboardView.vue'
import LoginView from '@/views/LoginView.vue'
import ScenarioView from '@/views/ScenarioView.vue'
import StatusView from '@/views/StatusView.vue'

declare module 'vue-router' {
  interface RouteMeta {
    public?: boolean
  }
}

const router = createRouter({
  history: createWebHistory(import.meta.env.BASE_URL),
  routes: [
    { path: '/', name: 'home', component: { render: () => null } },
    { path: '/login', name: 'login', component: LoginView, meta: { public: true } },
    { path: '/status', name: 'status', component: StatusView, meta: { public: true } },
    {
      path: '/organizations/:organizationId/buildings',
      name: 'buildings',
      component: BuildingsView,
      props: true,
    },
    {
      path: '/organizations/:organizationId/buildings/:buildingId',
      name: 'building',
      component: BuildingDetailView,
      props: true,
    },
    {
      path: '/organizations/:organizationId/buildings/:buildingId/live',
      name: 'building-live',
      component: LiveDashboardView,
      props: true,
    },
    {
      path: '/organizations/:organizationId/buildings/:buildingId/costs',
      name: 'building-costs',
      component: CostReportView,
      props: true,
    },
    {
      path: '/organizations/:organizationId/buildings/:buildingId/scenarios',
      name: 'building-scenarios',
      component: BuildingScenariosView,
      props: true,
    },
    {
      path: '/organizations/:organizationId/scenarios/:scenarioId',
      name: 'scenario',
      component: ScenarioView,
      props: true,
    },
    {
      path: '/organizations/:organizationId/alerts',
      name: 'alerts',
      component: AlertsView,
      props: true,
    },
    {
      path: '/organizations/:organizationId/alerts/:alertId',
      name: 'alert',
      component: AlertDetailView,
      props: true,
    },
    { path: '/:pathMatch(.*)*', redirect: { name: 'home' } },
  ],
})

router.beforeEach(async (to) => {
  const session = useSessionStore()
  try {
    await session.ensureLoaded()
  } catch {
    // API down: the status page explains which dependency failed.
    return to.name === 'status' ? true : { name: 'status' }
  }

  if (to.meta.public) {
    return to.name === 'login' && session.signedIn ? { name: 'home' } : true
  }
  if (!session.signedIn) {
    return { name: 'login', query: { next: to.fullPath } }
  }
  if (to.name === 'home') {
    const first = session.me?.memberships[0]
    return first
      ? { name: 'buildings', params: { organizationId: first.organizationId } }
      : { name: 'status' }
  }
  return true
})

export default router
