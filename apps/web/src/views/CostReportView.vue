<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'

import { ApiError } from '@/api/client'
import { getBuildingCosts } from '@/api/costs'
import { getBuilding } from '@/api/sites'
import type { BuildingCosts, BuildingDetail } from '@/api/types'
import { useApiErrors } from '@/composables/useApiErrors'
import {
  MAX_REPORT_DAYS,
  coverage,
  daysInRange,
  formatKwh,
  formatLocalDate,
  formatMoney,
  formatPercent,
  formatRate,
  localToday,
  monthToDate,
  presets,
  rangeErrors,
  rangeFromQuery,
  share,
  sortPeriods,
  type DateRange,
  type RangeErrors,
} from '@/costs/report'

const props = defineProps<{ organizationId: string; buildingId: string }>()

const route = useRoute()
const router = useRouter()
const handleError = useApiErrors()

type State =
  | { kind: 'loading' }
  | { kind: 'loaded'; building: BuildingDetail; report: BuildingCosts }
  | { kind: 'missing' }
  | { kind: 'forbidden' }
  | { kind: 'error'; message: string }

const state = ref<State>({ kind: 'loading' })
const building = ref<BuildingDetail | null>(null)
/** Values in the date inputs; the report itself follows the URL. */
const draft = reactive<DateRange>({ from: '', to: '' })
const fieldErrors = ref<RangeErrors>({})
let loadId = 0

const today = computed(() => (building.value ? localToday(building.value.timeZone) : ''))

/** Range for the current URL: the query when valid, otherwise month to date at the building. */
function currentRange(detail: BuildingDetail): DateRange {
  return rangeFromQuery(route.query, monthToDate(localToday(detail.timeZone)))
}

async function load(): Promise<void> {
  const id = ++loadId
  fieldErrors.value = {}
  state.value = { kind: 'loading' }
  try {
    // The building's time zone decides the default range, so it is loaded first.
    const detail = building.value?.id === props.buildingId
      ? building.value
      : await getBuilding(props.organizationId, props.buildingId)
    building.value = detail
    const range = currentRange(detail)
    Object.assign(draft, range)
    const report = await getBuildingCosts(props.organizationId, props.buildingId, range.from, range.to)
    if (id === loadId) {
      state.value = { kind: 'loaded', building: detail, report }
    }
  } catch (error) {
    if (id !== loadId) {
      return
    }
    if (error instanceof ApiError && error.status === 404) {
      // Buildings of other organizations also answer 404.
      state.value = { kind: 'missing' }
    } else if (error instanceof ApiError && error.status === 403) {
      state.value = { kind: 'forbidden' }
    } else if (error instanceof ApiError && error.status === 422) {
      fieldErrors.value = { from: error.field('from'), to: error.field('to') }
      state.value = { kind: 'error', message: 'The API did not accept these dates.' }
    } else {
      state.value = { kind: 'error', message: handleError(error) }
    }
  }
}

function show(range: DateRange): void {
  const errors = rangeErrors(range)
  fieldErrors.value = errors
  if (Object.keys(errors).length > 0) {
    return
  }
  const same = route.query.from === range.from && route.query.to === range.to
  if (same) {
    void load()
  } else {
    void router.replace({ query: { ...route.query, from: range.from, to: range.to } })
  }
}

watch(
  () => [props.organizationId, props.buildingId, route.query.from, route.query.to],
  () => void load(),
  { immediate: true },
)

const report = computed(() => (state.value.kind === 'loaded' ? state.value.report : null))
const currency = computed(() => report.value?.currency ?? null)
const money = (amount: number): string => (currency.value ? formatMoney(amount, currency.value) : '—')
const periods = computed(() => (report.value ? sortPeriods(report.value.periods) : []))
const maxDayKwh = computed(() => Math.max(0, ...(report.value?.days.map((d) => d.energyKwh) ?? [])))
const quickRanges = computed(() => (today.value ? presets(today.value) : []))

function isCurrent(range: DateRange): boolean {
  return report.value?.from === range.from && report.value?.to === range.to
}
</script>

<template>
  <section aria-labelledby="costs-heading">
    <p>
      <RouterLink :to="{ name: 'building', params: { organizationId, buildingId } }">← Building details</RouterLink>
    </p>

    <div v-if="state.kind === 'missing'" class="alert" role="alert">
      <h1 id="costs-heading">Building not found</h1>
      <p>It may have been removed, or it belongs to another organization.</p>
    </div>

    <div v-else-if="state.kind === 'forbidden'" class="alert" role="alert">
      <h1 id="costs-heading">Energy costs</h1>
      <p>Costs are visible to analysts, managers and admins. Ask an organization admin for access.</p>
    </div>

    <template v-else>
      <h1 id="costs-heading">{{ building ? `${building.name} — energy costs` : 'Energy costs' }}</h1>
      <p v-if="building" class="muted">
        Dates are local to the building ({{ building.timeZone }}). Each reading is priced by the tariff period at its
        start on the building's clock.
      </p>

      <form class="range-form" novalidate @submit.prevent="show({ ...draft })">
        <div>
          <label for="cost-from">From</label>
          <input
            id="cost-from"
            v-model="draft.from"
            type="date"
            min="2000-01-01"
            max="2100-12-31"
            required
            :aria-invalid="fieldErrors.from ? 'true' : undefined"
            aria-describedby="cost-from-error"
          />
          <p id="cost-from-error" class="field-error">{{ fieldErrors.from }}</p>
        </div>
        <div>
          <label for="cost-to">To</label>
          <input
            id="cost-to"
            v-model="draft.to"
            type="date"
            min="2000-01-01"
            max="2100-12-31"
            required
            :aria-invalid="fieldErrors.to ? 'true' : undefined"
            aria-describedby="cost-to-error"
          />
          <p id="cost-to-error" class="field-error">{{ fieldErrors.to }}</p>
        </div>
        <button type="submit" :disabled="state.kind === 'loading'">Show costs</button>
      </form>
      <p v-if="quickRanges.length > 0" class="presets">
        <template v-for="(preset, index) in quickRanges" :key="preset.label">
          <span v-if="index > 0" aria-hidden="true"> · </span>
          <RouterLink
            :to="{ query: { ...route.query, from: preset.range.from, to: preset.range.to } }"
            :aria-current="isCurrent(preset.range) ? 'true' : undefined"
          >
            {{ preset.label }}
          </RouterLink>
        </template>
        <span class="muted"> (at most {{ MAX_REPORT_DAYS }} days)</span>
      </p>

      <p v-if="state.kind === 'loading'" role="status">Loading costs…</p>

      <div v-else-if="state.kind === 'error'" class="alert" role="alert">
        <p>{{ state.message }}</p>
        <button type="button" @click="load()">Retry</button>
      </div>

      <template v-else-if="report">
        <h2 class="sr-only">Summary</h2>
        <p class="report-range">
          {{ formatLocalDate(report.from) }} – {{ formatLocalDate(report.to) }}
          <span class="muted">({{ daysInRange(report) }} day{{ daysInRange(report) === 1 ? '' : 's' }})</span>
        </p>

        <div v-if="!report.currency" class="alert" role="alert">
          <p>
            No tariff is assigned to this building, so its energy cannot be priced. An organization admin can assign
            one.
          </p>
        </div>

        <dl class="stat-tiles">
          <div class="tile">
            <dt>Cost</dt>
            <dd>{{ money(report.totals.cost) }}</dd>
          </div>
          <div class="tile">
            <dt>Energy</dt>
            <dd>{{ formatKwh(report.totals.energyKwh) }}</dd>
          </div>
          <div class="tile">
            <dt>Average price</dt>
            <dd>
              {{
                report.currency && report.totals.pricedEnergyKwh > 0
                  ? formatRate(report.totals.cost / report.totals.pricedEnergyKwh, report.currency, undefined, 4)
                  : '—'
              }}
            </dd>
          </div>
          <div class="tile" :class="{ 'tile-warning': report.totals.unpricedEnergyKwh > 0 }">
            <dt>Unpriced energy</dt>
            <dd>{{ formatKwh(report.totals.unpricedEnergyKwh) }}</dd>
          </div>
        </dl>
        <p v-if="report.totals.unpricedEnergyKwh > 0 && report.currency" class="muted">
          {{ report.totals.unpricedReadings }} reading{{ report.totals.unpricedReadings === 1 ? '' : 's' }} fell before
          the building's first tariff. Their energy is listed as unpriced and is not in the cost.
        </p>
        <p v-if="report.totals.readings === 0" class="empty">No readings were stored for these dates.</p>

        <template v-else>
          <h2>By tariff period</h2>
          <p v-if="periods.length === 0" class="empty">No energy in these dates was priced.</p>
          <div v-else class="table-scroll" tabindex="0" role="region" aria-label="Cost by tariff period">
            <table>
              <thead>
                <tr>
                  <th scope="col">Tariff</th>
                  <th scope="col">Period</th>
                  <th scope="col" class="num">Rate</th>
                  <th scope="col" class="num">Energy</th>
                  <th scope="col" class="num">Share of priced energy</th>
                  <th scope="col" class="num">Cost</th>
                </tr>
              </thead>
              <tbody>
                <tr v-for="p in periods" :key="`${p.tariffId}/${p.period}/${p.ratePerKwh}`">
                  <td>{{ p.tariffName }}</td>
                  <td>{{ p.period }}</td>
                  <td class="num">{{ report.currency ? formatRate(p.ratePerKwh, report.currency) : '—' }}</td>
                  <td class="num">{{ formatKwh(p.energyKwh) }}</td>
                  <td class="num">{{ formatPercent(share(p.energyKwh, report.totals.pricedEnergyKwh)) }}</td>
                  <td class="num">{{ money(p.cost) }}</td>
                </tr>
              </tbody>
            </table>
          </div>
          <p class="muted">
            Each line is rounded once to the currency's minor unit, as is the total, so lines may differ from the
            total by a cent.
          </p>

          <h2>By day</h2>
          <div class="table-scroll" tabindex="0" role="region" aria-label="Cost by day">
            <table>
              <thead>
                <tr>
                  <th scope="col">Date</th>
                  <th scope="col" class="num">Energy</th>
                  <th scope="col"><span class="sr-only">Energy compared with the busiest day</span></th>
                  <th scope="col" class="num">Unpriced</th>
                  <th scope="col" class="num">Cost</th>
                </tr>
              </thead>
              <tbody>
                <tr v-for="d in report.days" :key="d.date">
                  <td>{{ formatLocalDate(d.date) }}</td>
                  <td class="num">{{ d.readings === 0 ? 'No readings' : formatKwh(d.energyKwh) }}</td>
                  <td class="bar-cell" aria-hidden="true">
                    <span
                      v-if="maxDayKwh > 0 && d.energyKwh > 0"
                      class="bar"
                      :style="{ width: `${(d.energyKwh / maxDayKwh) * 100}%` }"
                    />
                  </td>
                  <td class="num">{{ d.unpricedEnergyKwh > 0 ? formatKwh(d.unpricedEnergyKwh) : '—' }}</td>
                  <td class="num">{{ d.readings === 0 ? '—' : money(d.cost) }}</td>
                </tr>
              </tbody>
            </table>
          </div>
        </template>

        <h2>By meter</h2>
        <p v-if="report.meters.length === 0" class="empty">This building has no meters yet.</p>
        <div v-else class="table-scroll" tabindex="0" role="region" aria-label="Cost by meter">
          <table>
            <thead>
              <tr>
                <th scope="col">Meter</th>
                <th scope="col">Kind</th>
                <th scope="col" class="num">Readings stored</th>
                <th scope="col" class="num">Energy</th>
                <th scope="col" class="num">Unpriced</th>
                <th scope="col" class="num">Cost</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="m in report.meters" :key="m.meterId">
                <td><code>{{ m.serial }}</code></td>
                <td>{{ m.kind }}</td>
                <td class="num">
                  {{ m.readings.toLocaleString() }} of {{ m.expectedReadings.toLocaleString() }}
                  <span class="muted">({{ formatPercent(coverage(m)) }})</span>
                </td>
                <td class="num">{{ formatKwh(m.energyKwh) }}</td>
                <td class="num">{{ m.unpricedEnergyKwh > 0 ? formatKwh(m.unpricedEnergyKwh) : '—' }}</td>
                <td class="num">{{ money(m.cost) }}</td>
              </tr>
            </tbody>
          </table>
        </div>
        <p class="muted">
          Missing readings are not estimated: the cost covers stored readings only, so a meter with gaps may cost more
          than shown.
        </p>
      </template>
    </template>
  </section>
</template>
