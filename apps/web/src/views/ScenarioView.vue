<script setup lang="ts">
import { computed, nextTick, reactive, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'

import { ApiError } from '@/api/client'
import { getScenario, getScenarioComparison, getScenarioVersion, saveScenarioVersion } from '@/api/scenarios'
import type { ScenarioComparison, ScenarioDetail, ScenarioVersion } from '@/api/types'
import { useApiErrors } from '@/composables/useApiErrors'
import { formatKwh, formatLocalDate, formatMoney, formatPercent, formatRate } from '@/costs/report'
import ScenarioForm from '@/scenarios/ScenarioForm.vue'
import {
  apiFieldErrors,
  changePercent,
  describeChange,
  differenceSummary,
  draftErrors,
  draftFromVersion,
  emptyDraft,
  formatSignedKwh,
  formatSignedMoney,
  sortPeriodComparisons,
  toContent,
  versionFromQuery,
  type DraftErrors,
  type ScenarioDraft,
} from '@/scenarios/editor'

const props = defineProps<{ organizationId: string; scenarioId: string }>()

const route = useRoute()
const router = useRouter()
const handleError = useApiErrors()

type State =
  | { kind: 'loading' }
  | { kind: 'loaded'; detail: ScenarioDetail; shown: ScenarioVersion }
  | { kind: 'missing' }
  | { kind: 'forbidden' }
  | { kind: 'error'; message: string }

type ComparisonState =
  | { kind: 'loading' }
  | { kind: 'loaded'; comparison: ScenarioComparison }
  | { kind: 'error'; message: string }

const state = ref<State>({ kind: 'loading' })
const comparisonState = ref<ComparisonState>({ kind: 'loading' })

const editing = ref(false)
const draft = reactive<ScenarioDraft>(emptyDraft({ from: '', to: '' }))
/** The latest version the user had loaded when they started editing; sent as `baseVersion`. */
const baseVersion = ref(0)
const errors = ref<DraftErrors>({})
const saveError = ref('')
/** Someone saved a newer version: the draft is kept and the page offers to reload the scenario. */
const conflict = ref(false)
const notice = ref('')
const busy = ref(false)
const formHeading = ref<HTMLElement | null>(null)
let loadId = 0

async function load(): Promise<void> {
  const id = ++loadId
  if (state.value.kind !== 'loaded' || state.value.detail.id !== props.scenarioId) {
    state.value = { kind: 'loading' }
  }
  try {
    const detail = await getScenario(props.organizationId, props.scenarioId)
    const number = versionFromQuery(
      route.query.version,
      detail.versions.map((v) => v.version),
      detail.latestVersion,
    )
    const shown =
      number === detail.current.version
        ? detail.current
        : await getScenarioVersion(props.organizationId, props.scenarioId, number)
    if (id !== loadId) {
      return
    }
    state.value = { kind: 'loaded', detail, shown }
    void loadComparison(id, number)
  } catch (error) {
    if (id !== loadId) {
      return
    }
    if (error instanceof ApiError && error.status === 404) {
      // Scenarios of other organizations also answer 404.
      state.value = { kind: 'missing' }
    } else if (error instanceof ApiError && error.status === 403) {
      state.value = { kind: 'forbidden' }
    } else {
      state.value = { kind: 'error', message: handleError(error) }
    }
  }
}

async function loadComparison(id: number, version: number): Promise<void> {
  comparisonState.value = { kind: 'loading' }
  try {
    const comparison = await getScenarioComparison(props.organizationId, props.scenarioId, version)
    if (id === loadId) {
      comparisonState.value = { kind: 'loaded', comparison }
    }
  } catch (error) {
    if (id === loadId) {
      comparisonState.value = { kind: 'error', message: handleError(error) }
    }
  }
}

function retryComparison(): void {
  if (state.value.kind === 'loaded') {
    void loadComparison(loadId, state.value.shown.version)
  }
}

async function startEdit(detail: ScenarioDetail, from: ScenarioVersion): Promise<void> {
  Object.assign(draft, draftFromVersion(from))
  baseVersion.value = detail.latestVersion
  errors.value = {}
  saveError.value = ''
  conflict.value = false
  notice.value = ''
  editing.value = true
  await nextTick()
  formHeading.value?.focus()
}

/** After a 409: reload the scenario, keep the draft and start from the new latest version. */
async function reloadAfterConflict(): Promise<void> {
  await load()
  if (state.value.kind === 'loaded') {
    baseVersion.value = state.value.detail.latestVersion
    conflict.value = false
  }
}

async function save(): Promise<void> {
  saveError.value = ''
  notice.value = ''
  const problems = draftErrors(draft, false)
  errors.value = problems
  if (Object.keys(problems).length > 0) {
    return
  }
  busy.value = true
  try {
    const detail = await saveScenarioVersion(props.organizationId, props.scenarioId, baseVersion.value, toContent(draft))
    editing.value = false
    if (detail.created === false) {
      notice.value = `Nothing was saved: this content is the same as version ${detail.latestVersion}.`
    } else {
      notice.value = `Saved as version ${detail.latestVersion}.`
    }
    const query = { ...route.query, version: String(detail.latestVersion) }
    if (route.query.version === query.version) {
      void load()
    } else {
      void router.replace({ query })
    }
  } catch (error) {
    if (error instanceof ApiError && error.status === 409 && error.code === 'stale_version') {
      conflict.value = true
    } else if (error instanceof ApiError && error.status === 422) {
      errors.value = apiFieldErrors(error.fields)
      saveError.value = 'The API did not accept this version.'
    } else {
      saveError.value = handleError(error)
    }
  } finally {
    busy.value = false
  }
}

watch(
  () => [props.organizationId, props.scenarioId, route.query.version],
  () => void load(),
  { immediate: true },
)

const comparison = computed(() => (comparisonState.value.kind === 'loaded' ? comparisonState.value.comparison : null))
const currency = computed(() => comparison.value?.currency ?? null)
const money = (amount: number): string => (currency.value ? formatMoney(amount, currency.value) : '—')
const signedMoney = (amount: number): string => (currency.value ? formatSignedMoney(amount, currency.value) : '—')
const periods = computed(() => (comparison.value ? sortPeriodComparisons(comparison.value.periods) : []))
const costChange = computed(() =>
  comparison.value ? changePercent(comparison.value.baseline.cost, comparison.value.scenario.cost) : null,
)
const isLatest = computed(
  () => state.value.kind === 'loaded' && state.value.shown.version === state.value.detail.latestVersion,
)
</script>

<template>
  <section aria-labelledby="scenario-heading">
    <p v-if="state.kind === 'loaded'">
      <RouterLink
        :to="{ name: 'building-scenarios', params: { organizationId, buildingId: state.detail.buildingId } }"
      >
        ← Scenarios for {{ state.detail.buildingName }}
      </RouterLink>
    </p>

    <p v-if="state.kind === 'loading'" role="status">Loading scenario…</p>

    <div v-else-if="state.kind === 'missing'" class="alert" role="alert">
      <h1 id="scenario-heading">Scenario not found</h1>
      <p>It may belong to another organization, or the link is wrong.</p>
    </div>

    <div v-else-if="state.kind === 'forbidden'" class="alert" role="alert">
      <h1 id="scenario-heading">Scenario</h1>
      <p>Scenarios are visible to analysts, managers and admins. Ask an organization admin for access.</p>
    </div>

    <div v-else-if="state.kind === 'error'" class="alert" role="alert">
      <h1 id="scenario-heading">Scenario</h1>
      <p>{{ state.message }}</p>
      <button type="button" @click="load">Retry</button>
    </div>

    <template v-else>
      <h1 id="scenario-heading">{{ state.detail.name }}</h1>
      <p class="muted">
        {{ state.detail.buildingName }} · times and dates on the building's clock ({{ state.detail.timeZone }})
      </p>

      <p v-if="notice" class="success" role="status">{{ notice }}</p>

      <nav aria-label="Versions" class="versions">
        <h2>Versions</h2>
        <ol reversed>
          <li v-for="v in state.detail.versions" :key="v.version">
            <RouterLink
              :to="{ query: { ...route.query, version: String(v.version) } }"
              :aria-current="v.version === state.shown.version ? 'page' : undefined"
            >
              Version {{ v.version }}
            </RouterLink>
            <span class="muted">
              — {{ v.createdBy.displayName }}, {{ new Date(v.createdAt).toLocaleString() }}, {{ v.changeCount }}
              change{{ v.changeCount === 1 ? '' : 's' }}
              <template v-if="v.version === state.detail.latestVersion">(latest)</template>
            </span>
          </li>
        </ol>
      </nav>

      <h2>Version {{ state.shown.version }}</h2>
      <p v-if="!isLatest" class="muted">
        You are looking at an older version. Saving from it creates version {{ state.detail.latestVersion + 1 }}.
      </p>
      <p>
        {{ formatLocalDate(state.shown.from) }} – {{ formatLocalDate(state.shown.to) }}
      </p>
      <ol class="change-list">
        <li v-for="(c, index) in state.shown.changes" :key="index">{{ describeChange(c) }}</li>
      </ol>
      <p v-if="state.shown.note" class="note">{{ state.shown.note }}</p>

      <p v-if="!editing">
        <button type="button" @click="startEdit(state.detail, state.shown)">Edit as a new version</button>
      </p>

      <section v-else class="panel" aria-labelledby="edit-heading">
        <h2 id="edit-heading" ref="formHeading" tabindex="-1">New version from version {{ state.shown.version }}</h2>
        <div v-if="conflict" class="alert" role="alert">
          <p>Someone saved a newer version of this scenario while you were editing. Your changes are still here.</p>
          <button type="button" @click="reloadAfterConflict">Reload the scenario</button>
        </div>
        <div v-if="saveError" class="alert" role="alert">
          <p>{{ saveError }}</p>
        </div>
        <ScenarioForm
          :draft="draft"
          :errors="errors"
          :busy="busy"
          :with-name="false"
          :submit-label="`Save as version ${baseVersion + 1}`"
          :time-zone="state.detail.timeZone"
          id-prefix="edit-scenario"
          @submit="save"
          @cancel="editing = false"
        />
      </section>

      <h2>Comparison</h2>
      <p v-if="comparisonState.kind === 'loading'" role="status">Pricing both schedules…</p>

      <div v-else-if="comparisonState.kind === 'error'" class="alert" role="alert">
        <p>{{ comparisonState.message }}</p>
        <button type="button" @click="retryComparison">Retry</button>
      </div>

      <template v-else-if="comparison">
        <div v-if="!comparison.currency" class="alert" role="alert">
          <p>{{ differenceSummary(comparison.baseline, comparison.difference, null) }}</p>
        </div>
        <p v-else class="report-range">
          {{ differenceSummary(comparison.baseline, comparison.difference, comparison.currency) }}
        </p>
        <p v-if="comparison.measuredReadings === 0" class="empty">
          No readings were stored for these dates, so there is nothing to compare.
        </p>

        <dl class="stat-tiles">
          <div class="tile">
            <dt>Measured cost</dt>
            <dd>{{ money(comparison.baseline.cost) }}</dd>
          </div>
          <div class="tile">
            <dt>Scenario cost</dt>
            <dd>{{ money(comparison.scenario.cost) }}</dd>
          </div>
          <div class="tile" :class="{ 'tile-good': comparison.difference.cost < 0, 'tile-warning': comparison.difference.cost > 0 }">
            <dt>Difference</dt>
            <dd>
              {{ signedMoney(comparison.difference.cost) }}
              <span v-if="costChange !== null" class="tile-sub">{{ formatPercent(costChange) }}</span>
            </dd>
          </div>
          <div class="tile">
            <dt>Energy change</dt>
            <dd>{{ formatSignedKwh(comparison.difference.energyKwh) }}</dd>
          </div>
        </dl>
        <p class="muted">
          {{ comparison.measuredReadings.toLocaleString() }} measured reading{{
            comparison.measuredReadings === 1 ? '' : 's'
          }}
          re-priced. The difference is rounded from the exact amounts, so it can differ by a cent from the two rounded
          totals.
        </p>
        <p v-if="comparison.baseline.unpricedEnergyKwh > 0 || comparison.scenario.unpricedEnergyKwh > 0" class="muted">
          Unpriced energy (before the building's first tariff): measured
          {{ formatKwh(comparison.baseline.unpricedEnergyKwh) }}, scenario
          {{ formatKwh(comparison.scenario.unpricedEnergyKwh) }}. It is not in either cost.
        </p>

        <h3>By tariff period</h3>
        <p v-if="periods.length === 0" class="empty">No energy in these dates was priced.</p>
        <div v-else class="table-scroll" tabindex="0" role="region" aria-label="Measured and scenario cost by tariff period">
          <table>
            <thead>
              <tr>
                <th scope="col">Tariff</th>
                <th scope="col">Period</th>
                <th scope="col" class="num">Rate</th>
                <th scope="col" class="num">Measured energy</th>
                <th scope="col" class="num">Scenario energy</th>
                <th scope="col" class="num">Measured cost</th>
                <th scope="col" class="num">Scenario cost</th>
                <th scope="col" class="num">Difference</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="p in periods" :key="`${p.tariffId}/${p.period}/${p.ratePerKwh}`">
                <td>{{ p.tariffName }}</td>
                <td>{{ p.period }}</td>
                <td class="num">{{ comparison.currency ? formatRate(p.ratePerKwh, comparison.currency) : '—' }}</td>
                <td class="num">{{ formatKwh(p.baselineEnergyKwh) }}</td>
                <td class="num">{{ formatKwh(p.scenarioEnergyKwh) }}</td>
                <td class="num">{{ money(p.baselineCost) }}</td>
                <td class="num">{{ money(p.scenarioCost) }}</td>
                <td class="num">{{ signedMoney(p.scenarioCost - p.baselineCost) }}</td>
              </tr>
            </tbody>
          </table>
        </div>

        <h3>What each change touched</h3>
        <div class="table-scroll" tabindex="0" role="region" aria-label="Energy matched, moved and removed by each change">
          <table>
            <thead>
              <tr>
                <th scope="col">Change</th>
                <th scope="col" class="num">Readings in window</th>
                <th scope="col" class="num">Energy in window</th>
                <th scope="col" class="num">Moved</th>
                <th scope="col" class="num">Removed</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="c in comparison.changes" :key="c.position">
                <td>{{ c.position + 1 }}. {{ describeChange(c) }}</td>
                <td class="num">{{ c.readings.toLocaleString() }}</td>
                <td class="num">{{ formatKwh(c.matchedKwh) }}</td>
                <td class="num">{{ c.movedKwh > 0 ? formatKwh(c.movedKwh) : '—' }}</td>
                <td class="num">{{ c.removedKwh > 0 ? formatKwh(c.removedKwh) : '—' }}</td>
              </tr>
            </tbody>
          </table>
        </div>
        <p v-if="comparison.changes.some((c) => c.readings === 0)" class="muted">
          A change with no readings in its window had nothing to act on in these dates.
        </p>

        <h3>Assumptions</h3>
        <ul>
          <li v-for="a in comparison.assumptions" :key="a">{{ a }}</li>
        </ul>
        <p class="muted digest">
          Version {{ comparison.version }} content digest <code>{{ comparison.contentDigest.slice(0, 12) }}</code>.
          Costs use the readings and tariffs stored now.
        </p>
      </template>
    </template>
  </section>
</template>
