<script setup lang="ts">
import { computed, nextTick, reactive, ref, watch } from 'vue'
import { RouterLink } from 'vue-router'

import { acknowledgeAlert, getAlert, resolveAlert } from '@/api/alerts'
import { ApiError } from '@/api/client'
import { OPERATOR_RESOLUTIONS, type AlertDetail, type OperatorResolution } from '@/api/types'
import {
  KIND_LABELS,
  RESOLUTION_LABELS,
  SEVERITY_LABELS,
  coverageText,
  formatKwh,
  formatUtc,
  historyText,
  localWindow,
  noteError,
  normalizeNote,
  offsetText,
  statusText,
} from '@/alerts/inbox'
import { useApiErrors } from '@/composables/useApiErrors'

const props = defineProps<{ organizationId: string; alertId: string }>()

const handleError = useApiErrors()

type State =
  | { kind: 'loading' }
  | { kind: 'loaded'; alert: AlertDetail }
  | { kind: 'missing' }
  | { kind: 'error'; message: string }

const state = ref<State>({ kind: 'loading' })
const busy = ref(false)
/** Set when the alert changed under the user (409): their form is kept, the page offers a reload. */
const conflict = ref('')
const actionError = ref('')
const done = ref('')
const ackNote = ref('')
const resolveForm = reactive<{ resolution: OperatorResolution | ''; note: string }>({ resolution: '', note: '' })
const fieldErrors = ref<{ ackNote?: string; resolution?: string; note?: string }>({})
const heading = ref<HTMLElement | null>(null)
let loadId = 0

async function load(): Promise<void> {
  const id = ++loadId
  conflict.value = ''
  actionError.value = ''
  if (state.value.kind !== 'loaded' || state.value.alert.id !== props.alertId) {
    state.value = { kind: 'loading' }
  }
  try {
    const alert = await getAlert(props.organizationId, props.alertId)
    if (id === loadId) {
      state.value = { kind: 'loaded', alert }
    }
  } catch (error) {
    if (id !== loadId) {
      return
    }
    state.value =
      error instanceof ApiError && error.status === 404
        ? { kind: 'missing' }
        : { kind: 'error', message: handleError(error) }
  }
}

watch(
  () => [props.organizationId, props.alertId],
  () => {
    done.value = ''
    ackNote.value = ''
    resolveForm.resolution = ''
    resolveForm.note = ''
    fieldErrors.value = {}
    void load()
  },
  { immediate: true },
)

const alert = computed(() => (state.value.kind === 'loaded' ? state.value.alert : null))
const canAcknowledge = computed(() => alert.value?.allowedActions.includes('acknowledge') ?? false)
const canResolve = computed(() => alert.value?.allowedActions.includes('resolve') ?? false)

/** Runs a command; maps the API's 409/422 answers onto the page. */
async function run(command: (alert: AlertDetail) => Promise<AlertDetail>, success: string): Promise<boolean> {
  const current = alert.value
  if (!current || busy.value) {
    return false
  }
  busy.value = true
  conflict.value = ''
  actionError.value = ''
  done.value = ''
  try {
    const updated = await command(current)
    state.value = { kind: 'loaded', alert: updated }
    done.value = success
    await nextTick()
    heading.value?.focus()
    return true
  } catch (error) {
    if (error instanceof ApiError && error.status === 409) {
      conflict.value =
        error.code === 'stale_version'
          ? 'Someone else changed this alert since you opened it. Reload it to see the latest state; your note is kept.'
          : `${error.message} Reload the alert to see its current state.`
    } else if (error instanceof ApiError && error.status === 422) {
      fieldErrors.value = {
        ...fieldErrors.value,
        resolution: error.field('resolution'),
        note: error.field('note'),
      }
      actionError.value = error.field('version') ?? 'The API did not accept this change. Check the fields below.'
    } else if (error instanceof ApiError && error.status === 404) {
      state.value = { kind: 'missing' }
    } else {
      actionError.value = handleError(error)
    }
    return false
  } finally {
    busy.value = false
  }
}

async function acknowledge(): Promise<void> {
  const message = noteError(ackNote.value, false)
  fieldErrors.value = { ackNote: message }
  if (message) {
    return
  }
  const note = normalizeNote(ackNote.value)
  if (await run((a) => acknowledgeAlert(props.organizationId, a.id, a.version, note), 'Alert acknowledged.')) {
    ackNote.value = ''
  }
}

async function resolve(): Promise<void> {
  const errors = {
    resolution: resolveForm.resolution === '' ? 'Choose how the alert was resolved.' : undefined,
    note: noteError(resolveForm.note, true),
  }
  fieldErrors.value = errors
  if (errors.resolution || errors.note || resolveForm.resolution === '') {
    return
  }
  const resolution = resolveForm.resolution
  const note = normalizeNote(resolveForm.note) ?? ''
  if (await run((a) => resolveAlert(props.organizationId, a.id, a.version, resolution, note), 'Alert resolved.')) {
    resolveForm.resolution = ''
    resolveForm.note = ''
  }
}

const RESOLUTION_HINTS: Record<OperatorResolution, string> = {
  action_taken: 'Something was wrong and was fixed or switched off.',
  expected_usage: 'The usage was planned or normal for that day (an event, cleaning, a test).',
}
</script>

<template>
  <section aria-labelledby="alert-heading">
    <p>
      <RouterLink :to="{ name: 'alerts', params: { organizationId } }">← All alerts</RouterLink>
    </p>

    <p v-if="state.kind === 'loading'" role="status">Loading alert…</p>

    <div v-else-if="state.kind === 'missing'" class="alert" role="alert">
      <h1 id="alert-heading">Alert not found</h1>
      <p>It may belong to another organization, or the link is wrong.</p>
    </div>

    <div v-else-if="state.kind === 'error'" class="alert" role="alert">
      <h1 id="alert-heading">Alert</h1>
      <p>{{ state.message }}</p>
      <button type="button" @click="load">Try again</button>
    </div>

    <template v-else-if="alert">
      <h1 id="alert-heading" ref="heading" tabindex="-1">
        {{ KIND_LABELS[alert.kind] }} — {{ alert.meterSerial }}, {{ alert.localDate }}
      </h1>
      <p>
        <span class="badge" :class="`badge-${alert.severity}`">{{ SEVERITY_LABELS[alert.severity] }}</span>
        <strong class="status-text">{{ statusText(alert.status, alert.resolution) }}</strong>
      </p>
      <p v-if="done" class="success" role="status">{{ done }}</p>

      <p class="explanation">{{ alert.explanation }}</p>

      <p v-if="alert.replacedByAlertId" class="notice">
        A newer evaluation of this day replaced this anomaly.
        <RouterLink :to="{ name: 'alert', params: { organizationId, alertId: alert.replacedByAlertId } }">
          See the newer alert →
        </RouterLink>
      </p>
      <p v-if="alert.replacesAlertId" class="muted">
        This alert replaces
        <RouterLink :to="{ name: 'alert', params: { organizationId, alertId: alert.replacesAlertId } }">
          an earlier alert for the same period</RouterLink>.
      </p>

      <dl class="facts">
        <dt>Building</dt>
        <dd>
          <RouterLink :to="{ name: 'building', params: { organizationId, buildingId: alert.buildingId } }">
            {{ alert.buildingName }}
          </RouterLink>
        </dd>
        <dt>Meter</dt>
        <dd>{{ alert.meterSerial }}</dd>
        <dt>When</dt>
        <dd>
          {{ alert.localDate }}, {{ localWindow(alert) }} building time ({{ alert.timeZone }},
          {{ offsetText(alert.localStartsAt) }})
        </dd>
        <dt>Used</dt>
        <dd>{{ formatKwh(alert.observedKwh) }} over {{ alert.readingCount }} readings</dd>
        <dt>Usual</dt>
        <dd>
          {{ formatKwh(alert.expectedKwh) }}
          <template v-if="alert.ratioToExpected !== null"> ({{ alert.ratioToExpected }}× usual)</template>
        </dd>
        <dt>Upper usual</dt>
        <dd>{{ formatKwh(alert.upperKwh) }} (90th percentiles of the same slots)</dd>
        <dt>Day coverage</dt>
        <dd>{{ coverageText(alert.evaluation) }}</dd>
        <dt>Raised</dt>
        <dd>{{ formatUtc(alert.raisedAt) }}</dd>
        <dt>Rules</dt>
        <dd>Anomaly rules v{{ alert.ruleVersion }}</dd>
      </dl>

      <div v-if="conflict" class="alert" role="alert">
        <p>{{ conflict }}</p>
        <button type="button" @click="load">Reload alert</button>
      </div>
      <p v-if="actionError" class="alert" role="alert">{{ actionError }}</p>

      <section v-if="canAcknowledge" class="panel" aria-labelledby="ack-heading">
        <h2 id="ack-heading">Acknowledge</h2>
        <p class="muted">Let the team know someone is looking into it.</p>
        <form novalidate @submit.prevent="acknowledge">
          <label for="ack-note">Note (optional)</label>
          <textarea
            id="ack-note"
            v-model="ackNote"
            rows="2"
            :aria-invalid="fieldErrors.ackNote ? 'true' : undefined"
            aria-describedby="ack-note-error"
          />
          <p id="ack-note-error" class="field-error">{{ fieldErrors.ackNote }}</p>
          <button type="submit" :disabled="busy">{{ busy ? 'Saving…' : 'Acknowledge' }}</button>
        </form>
      </section>

      <section v-if="canResolve" class="panel" aria-labelledby="resolve-heading">
        <h2 id="resolve-heading">Resolve</h2>
        <form novalidate @submit.prevent="resolve">
          <fieldset :aria-invalid="fieldErrors.resolution ? 'true' : undefined" aria-describedby="resolution-error">
            <legend>Outcome</legend>
            <label v-for="r in OPERATOR_RESOLUTIONS" :key="r" class="choice">
              <input v-model="resolveForm.resolution" type="radio" name="resolution" :value="r" />
              <span>
                <strong>{{ RESOLUTION_LABELS[r] }}</strong>
                <span class="muted"> — {{ RESOLUTION_HINTS[r] }}</span>
              </span>
            </label>
          </fieldset>
          <p id="resolution-error" class="field-error">{{ fieldErrors.resolution }}</p>
          <label for="resolve-note">Note</label>
          <textarea
            id="resolve-note"
            v-model="resolveForm.note"
            rows="3"
            :aria-invalid="fieldErrors.note ? 'true' : undefined"
            aria-describedby="resolve-note-error"
          />
          <p id="resolve-note-error" class="field-error">{{ fieldErrors.note }}</p>
          <button type="submit" :disabled="busy">{{ busy ? 'Saving…' : 'Resolve alert' }}</button>
        </form>
      </section>

      <section aria-labelledby="history-heading">
        <h2 id="history-heading">History</h2>
        <ol class="history">
          <li v-for="entry in alert.history" :key="entry.version">
            <strong>{{ historyText(entry) }}</strong>
            <span class="muted"> · {{ formatUtc(entry.occurredAt) }}</span>
            <p v-if="entry.note" class="history-note">{{ entry.note }}</p>
          </li>
        </ol>
      </section>
    </template>
  </section>
</template>
