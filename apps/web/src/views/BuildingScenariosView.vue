<script setup lang="ts">
import { nextTick, reactive, ref, watch } from 'vue'
import { useRouter } from 'vue-router'

import { ApiError } from '@/api/client'
import { createScenario, listScenarios } from '@/api/scenarios'
import { getBuilding } from '@/api/sites'
import type { BuildingDetail, ScenarioSummary } from '@/api/types'
import { useApiErrors } from '@/composables/useApiErrors'
import { addDays, localToday } from '@/costs/report'
import ScenarioForm from '@/scenarios/ScenarioForm.vue'
import { apiFieldErrors, draftErrors, emptyDraft, toContent, type DraftErrors, type ScenarioDraft } from '@/scenarios/editor'

const props = defineProps<{ organizationId: string; buildingId: string }>()

const router = useRouter()
const handleError = useApiErrors()

type State =
  | { kind: 'loading' }
  | { kind: 'loaded'; building: BuildingDetail }
  | { kind: 'missing' }
  | { kind: 'forbidden' }
  | { kind: 'error'; message: string }

const state = ref<State>({ kind: 'loading' })
const items = ref<ScenarioSummary[]>([])
const nextCursor = ref<string | null>(null)
const loadingMore = ref(false)
const moreError = ref('')

const creating = ref(false)
const draft = reactive<ScenarioDraft>(emptyDraft({ from: '', to: '' }))
const errors = ref<DraftErrors>({})
const saveError = ref('')
const busy = ref(false)
const formHeading = ref<HTMLElement | null>(null)
let loadId = 0

async function load(): Promise<void> {
  const id = ++loadId
  state.value = { kind: 'loading' }
  try {
    const [building, page] = await Promise.all([
      getBuilding(props.organizationId, props.buildingId),
      listScenarios(props.organizationId, props.buildingId),
    ])
    if (id !== loadId) {
      return
    }
    items.value = page.items
    nextCursor.value = page.nextCursor
    state.value = { kind: 'loaded', building }
  } catch (error) {
    if (id !== loadId) {
      return
    }
    if (error instanceof ApiError && error.status === 404) {
      state.value = { kind: 'missing' }
    } else if (error instanceof ApiError && error.status === 403) {
      state.value = { kind: 'forbidden' }
    } else {
      state.value = { kind: 'error', message: handleError(error) }
    }
  }
}

async function loadMore(): Promise<void> {
  if (!nextCursor.value) {
    return
  }
  loadingMore.value = true
  moreError.value = ''
  try {
    const page = await listScenarios(props.organizationId, props.buildingId, nextCursor.value)
    items.value = [...items.value, ...page.items]
    nextCursor.value = page.nextCursor
  } catch (error) {
    moreError.value = handleError(error)
  } finally {
    loadingMore.value = false
  }
}

async function startCreate(building: BuildingDetail): Promise<void> {
  // The last 30 days at the building: recent readings to re-price.
  const today = localToday(building.timeZone)
  Object.assign(draft, emptyDraft({ from: addDays(today, -30), to: addDays(today, -1) }))
  errors.value = {}
  saveError.value = ''
  creating.value = true
  await nextTick()
  formHeading.value?.focus()
}

async function save(): Promise<void> {
  saveError.value = ''
  const problems = draftErrors(draft, true)
  errors.value = problems
  if (Object.keys(problems).length > 0) {
    return
  }
  busy.value = true
  try {
    const detail = await createScenario(props.organizationId, props.buildingId, draft.name.trim(), toContent(draft))
    void router.push({
      name: 'scenario',
      params: { organizationId: props.organizationId, scenarioId: detail.id },
    })
  } catch (error) {
    if (error instanceof ApiError && error.status === 409 && error.code === 'scenario_name_taken') {
      errors.value = { name: error.message }
    } else if (error instanceof ApiError && error.status === 422) {
      errors.value = apiFieldErrors(error.fields)
      saveError.value = 'The API did not accept this scenario.'
    } else {
      saveError.value = handleError(error)
    }
  } finally {
    busy.value = false
  }
}

watch(() => [props.organizationId, props.buildingId], () => void load(), { immediate: true })
</script>

<template>
  <section aria-labelledby="scenarios-heading">
    <p>
      <RouterLink :to="{ name: 'building', params: { organizationId, buildingId } }">← Building details</RouterLink>
    </p>

    <p v-if="state.kind === 'loading'" role="status">Loading scenarios…</p>

    <div v-else-if="state.kind === 'missing'" class="alert" role="alert">
      <h1 id="scenarios-heading">Building not found</h1>
      <p>It may have been removed, or it belongs to another organization.</p>
    </div>

    <div v-else-if="state.kind === 'forbidden'" class="alert" role="alert">
      <h1 id="scenarios-heading">Scenarios</h1>
      <p>Scenarios are visible to analysts, managers and admins. Ask an organization admin for access.</p>
    </div>

    <div v-else-if="state.kind === 'error'" class="alert" role="alert">
      <h1 id="scenarios-heading">Scenarios</h1>
      <p>{{ state.message }}</p>
      <button type="button" @click="load">Retry</button>
    </div>

    <template v-else>
      <h1 id="scenarios-heading">{{ state.building.name }} — scenarios</h1>
      <p class="muted">
        A scenario re-prices this building's measured readings as if part of the load had run at another time or not at
        all. Nothing in the building is switched or controlled.
      </p>

      <p v-if="!creating">
        <button type="button" @click="startCreate(state.building)">New scenario</button>
      </p>

      <section v-else class="panel" aria-labelledby="new-scenario-heading">
        <h2 id="new-scenario-heading" ref="formHeading" tabindex="-1">New scenario</h2>
        <div v-if="saveError" class="alert" role="alert">
          <p>{{ saveError }}</p>
        </div>
        <ScenarioForm
          :draft="draft"
          :errors="errors"
          :busy="busy"
          with-name
          submit-label="Save and compare"
          :time-zone="state.building.timeZone"
          id-prefix="new-scenario"
          @submit="save"
          @cancel="creating = false"
        />
      </section>

      <h2>Saved scenarios</h2>
      <p v-if="items.length === 0" class="empty">No scenarios for this building yet.</p>
      <table v-else>
        <thead>
          <tr>
            <th scope="col">Name</th>
            <th scope="col" class="num">Versions</th>
            <th scope="col">Last saved</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="s in items" :key="s.id">
            <td>
              <RouterLink :to="{ name: 'scenario', params: { organizationId, scenarioId: s.id } }">{{ s.name }}</RouterLink>
            </td>
            <td class="num">{{ s.latestVersion }}</td>
            <td>{{ new Date(s.updatedAt).toLocaleString() }}</td>
          </tr>
        </tbody>
      </table>
      <p v-if="nextCursor">
        <button type="button" :disabled="loadingMore" @click="loadMore">
          {{ loadingMore ? 'Loading…' : 'Show more' }}
        </button>
      </p>
      <p v-if="moreError" class="alert" role="alert">{{ moreError }}</p>
    </template>
  </section>
</template>
