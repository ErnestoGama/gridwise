<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { RouterLink, useRoute, useRouter } from 'vue-router'

import { listAlerts } from '@/api/alerts'
import { ApiError } from '@/api/client'
import { listBuildings } from '@/api/sites'
import { ALERT_KINDS, ALERT_SEVERITIES, type AlertSummary, type Building } from '@/api/types'
import {
  KIND_LABELS,
  SEVERITY_LABELS,
  STATUS_CHOICES,
  STATUS_LABELS,
  apiFilters,
  durationText,
  formatKwh,
  formatUtc,
  inboxQueryFrom,
  inboxQueryTo,
  ratioText,
  statusText,
  type InboxQuery,
} from '@/alerts/inbox'
import { useApiErrors } from '@/composables/useApiErrors'

const props = defineProps<{ organizationId: string }>()

const route = useRoute()
const router = useRouter()
const handleError = useApiErrors()

type State =
  | { kind: 'loading' }
  | { kind: 'loaded' }
  | { kind: 'forbidden' }
  | { kind: 'error'; message: string }

const state = ref<State>({ kind: 'loading' })
const alerts = ref<AlertSummary[]>([])
const nextCursor = ref<string | null>(null)
const loadingMore = ref(false)
const moreError = ref('')
const buildings = ref<Building[]>([])
let loadId = 0

const filters = computed<InboxQuery>(() => inboxQueryFrom(route.query))

async function load(): Promise<void> {
  const id = ++loadId
  state.value = { kind: 'loading' }
  moreError.value = ''
  try {
    const page = await listAlerts(props.organizationId, apiFilters(filters.value))
    if (id !== loadId) {
      return
    }
    alerts.value = page.items
    nextCursor.value = page.nextCursor
    state.value = { kind: 'loaded' }
  } catch (error) {
    if (id !== loadId) {
      return
    }
    state.value =
      error instanceof ApiError && (error.status === 403 || error.status === 404)
        ? { kind: 'forbidden' }
        : { kind: 'error', message: handleError(error) }
  }
}

async function loadMore(): Promise<void> {
  if (!nextCursor.value || loadingMore.value) {
    return
  }
  const id = loadId
  loadingMore.value = true
  moreError.value = ''
  try {
    const page = await listAlerts(props.organizationId, apiFilters(filters.value), nextCursor.value)
    if (id === loadId) {
      alerts.value = [...alerts.value, ...page.items]
      nextCursor.value = page.nextCursor
    }
  } catch (error) {
    if (id === loadId) {
      moreError.value = handleError(error)
    }
  } finally {
    loadingMore.value = false
  }
}

/** Buildings for the filter; the inbox still works if they cannot be loaded. */
async function loadBuildings(): Promise<void> {
  buildings.value = []
  const found: Building[] = []
  let cursor: string | null = null
  try {
    // Organizations have a handful of buildings; stop after a few pages anyway.
    for (let page = 0; page < 8; page++) {
      const result = await listBuildings(props.organizationId, cursor)
      found.push(...result.items)
      cursor = result.nextCursor
      if (!cursor) {
        break
      }
    }
  } catch {
    // The filter is optional; the list itself reports API problems.
  }
  buildings.value = found
}

function setFilter(change: Partial<InboxQuery>): void {
  void router.replace({ query: inboxQueryTo({ ...filters.value, ...change }) })
}

function onSelect(name: 'severity' | 'kind' | 'buildingId', event: Event): void {
  const value = (event.target as HTMLSelectElement).value
  setFilter({ [name]: value === '' ? null : value })
}

watch(
  () => props.organizationId,
  () => void loadBuildings(),
  { immediate: true },
)

watch(
  () => [props.organizationId, filters.value.status, filters.value.severity, filters.value.kind, filters.value.buildingId],
  () => void load(),
  { immediate: true },
)

const filtered = computed(() => filters.value.severity !== null || filters.value.kind !== null || filters.value.buildingId !== null)
const unknownBuilding = computed(
  () => filters.value.buildingId !== null && buildings.value.length > 0
    && !buildings.value.some((b) => b.id === filters.value.buildingId),
)
</script>

<template>
  <section aria-labelledby="alerts-heading">
    <h1 id="alerts-heading">Alerts</h1>
    <p class="muted">
      Unusual consumption found by the anomaly rules, newest first. An alert shows unusual usage, not a confirmed
      fault. Dates are the building's local dates.
    </p>

    <nav class="tabs" aria-label="Alert status">
      <RouterLink
        v-for="choice in STATUS_CHOICES"
        :key="choice"
        :to="{ query: inboxQueryTo({ ...filters, status: choice }) }"
        :aria-current="filters.status === choice ? 'page' : undefined"
        replace
      >
        {{ STATUS_LABELS[choice] }}
      </RouterLink>
    </nav>

    <form class="range-form" @submit.prevent>
      <div>
        <label for="alert-severity">Severity</label>
        <select id="alert-severity" :value="filters.severity ?? ''" @change="onSelect('severity', $event)">
          <option value="">Any severity</option>
          <option v-for="s in ALERT_SEVERITIES" :key="s" :value="s">{{ SEVERITY_LABELS[s] }}</option>
        </select>
      </div>
      <div>
        <label for="alert-kind">Kind</label>
        <select id="alert-kind" :value="filters.kind ?? ''" @change="onSelect('kind', $event)">
          <option value="">Any kind</option>
          <option v-for="k in ALERT_KINDS" :key="k" :value="k">{{ KIND_LABELS[k] }}</option>
        </select>
      </div>
      <div>
        <label for="alert-building">Building</label>
        <select id="alert-building" :value="filters.buildingId ?? ''" @change="onSelect('buildingId', $event)">
          <option value="">All buildings</option>
          <option v-if="unknownBuilding" :value="filters.buildingId ?? ''">Building not in the list</option>
          <option v-for="b in buildings" :key="b.id" :value="b.id">{{ b.name }}</option>
        </select>
      </div>
      <button
        v-if="filtered"
        type="button"
        class="link"
        @click="setFilter({ severity: null, kind: null, buildingId: null })"
      >
        Clear filters
      </button>
    </form>

    <p v-if="state.kind === 'loading'" role="status">Loading alerts…</p>

    <div v-else-if="state.kind === 'forbidden'" class="alert" role="alert">
      <p>You are not a member of this organization, or your role does not allow reading alerts.</p>
    </div>

    <div v-else-if="state.kind === 'error'" class="alert" role="alert">
      <p>{{ state.message }}</p>
      <button type="button" @click="load">Try again</button>
    </div>

    <template v-else>
      <p v-if="alerts.length === 0" class="empty">
        {{ filtered || filters.status !== 'open' ? 'No alerts match these filters.' : 'No open alerts. Nothing needs attention right now.' }}
      </p>
      <div v-else class="table-scroll">
        <table>
          <thead>
            <tr>
              <th scope="col">Alert</th>
              <th scope="col">Severity</th>
              <th scope="col">Building · meter</th>
              <th scope="col">Day</th>
              <th scope="col" class="num">Used</th>
              <th scope="col">Status</th>
              <th scope="col">Raised</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="a in alerts" :key="a.id" :class="`severity-${a.severity}`">
              <td>
                <RouterLink :to="{ name: 'alert', params: { organizationId, alertId: a.id } }">
                  {{ KIND_LABELS[a.kind] }}
                </RouterLink>
                <div class="muted">{{ durationText(a.startsAt, a.endsAt) }}</div>
              </td>
              <td><span class="badge" :class="`badge-${a.severity}`">{{ SEVERITY_LABELS[a.severity] }}</span></td>
              <td>{{ a.buildingName }} · {{ a.meterSerial }}</td>
              <td>{{ a.localDate }}</td>
              <td class="num">
                {{ formatKwh(a.observedKwh) }}
                <div class="muted">{{ ratioText(a.observedKwh, a.expectedKwh) ?? `usual ${formatKwh(a.expectedKwh)}` }}</div>
              </td>
              <td>{{ statusText(a.status, a.resolution) }}</td>
              <td>{{ formatUtc(a.raisedAt) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
      <p v-if="moreError" class="alert" role="alert">{{ moreError }}</p>
      <button v-if="nextCursor" type="button" :disabled="loadingMore" @click="loadMore">
        {{ loadingMore ? 'Loading…' : 'Show more' }}
      </button>
    </template>
  </section>
</template>
