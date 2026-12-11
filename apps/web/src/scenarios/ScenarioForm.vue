<script setup lang="ts">
// Number fields are text inputs: v-model would turn type="number" values into
// numbers (or ''), and the checks below read the exact text the user typed.
import { computed } from 'vue'

import { SCENARIO_KINDS, WEEKDAYS } from '@/api/types'
import {
  DAY_LABELS,
  KIND_LABELS,
  MAX_CHANGES,
  MAX_SCENARIO_DAYS,
  NAME_MAX_LENGTH,
  NOTE_MAX_LENGTH,
  emptyChange,
  errorsForChange,
  quarterHours,
  type DraftErrors,
  type ScenarioDraft,
} from './editor'

/**
 * Form for a scenario version. The parent owns the draft (a reactive object)
 * and the errors, so a refused save keeps everything the user typed.
 */
const props = defineProps<{
  draft: ScenarioDraft
  errors: DraftErrors
  busy: boolean
  /** Shows the name field (new scenarios only). */
  withName: boolean
  submitLabel: string
  timeZone: string
  idPrefix: string
}>()

const emit = defineEmits<{ submit: []; cancel: [] }>()

const starts = quarterHours('start')
const ends = quarterHours('end')
const id = (name: string) => `${props.idPrefix}-${name}`
const changeErrors = computed(() => props.draft.changes.map((_, i) => errorsForChange(props.errors, i)))

function addChange(): void {
  if (props.draft.changes.length < MAX_CHANGES) {
    props.draft.changes.push(emptyChange())
  }
}

function removeChange(index: number): void {
  props.draft.changes.splice(index, 1)
}

function onKind(index: number): void {
  const change = props.draft.changes[index]
  if (change.kind === 'shift_load' && change.shiftMinutes.trim() === '') {
    change.shiftMinutes = '-60'
  }
}
</script>

<template>
  <form class="scenario-form" novalidate @submit.prevent="emit('submit')">
    <p v-if="Object.keys(errors).length > 0" class="alert" role="alert">
      Some fields need attention. The problems are listed next to each field.
    </p>

    <div v-if="withName" class="field">
      <label :for="id('name')">Name</label>
      <input
        :id="id('name')"
        v-model="draft.name"
        type="text"
        :maxlength="NAME_MAX_LENGTH"
        required
        :aria-invalid="errors.name ? 'true' : undefined"
        :aria-describedby="id('name-error')"
      />
      <p :id="id('name-error')" class="field-error">{{ errors.name }}</p>
    </div>

    <fieldset>
      <legend>Dates to re-price</legend>
      <p class="muted">Local dates at the building ({{ timeZone }}), at most {{ MAX_SCENARIO_DAYS }} days.</p>
      <div class="range-form">
        <div>
          <label :for="id('from')">From</label>
          <input
            :id="id('from')"
            v-model="draft.from"
            type="date"
            min="2000-01-01"
            max="2100-12-31"
            required
            :aria-invalid="errors.from ? 'true' : undefined"
            :aria-describedby="id('from-error')"
          />
          <p :id="id('from-error')" class="field-error">{{ errors.from }}</p>
        </div>
        <div>
          <label :for="id('to')">To</label>
          <input
            :id="id('to')"
            v-model="draft.to"
            type="date"
            min="2000-01-01"
            max="2100-12-31"
            required
            :aria-invalid="errors.to ? 'true' : undefined"
            :aria-describedby="id('to-error')"
          />
          <p :id="id('to-error')" class="field-error">{{ errors.to }}</p>
        </div>
      </div>
    </fieldset>

    <h3>Schedule changes</h3>
    <p class="muted">
      Windows on the same day must not overlap. Times are on the building's clock; a window ends before its end time.
    </p>
    <p v-if="errors.changes" class="field-error" role="alert">{{ errors.changes }}</p>

    <fieldset v-for="(change, index) in draft.changes" :key="index" class="change">
      <legend>Change {{ index + 1 }}</legend>
      <p v-if="changeErrors[index]['']" class="field-error" role="alert">{{ changeErrors[index][''] }}</p>

      <div class="change-grid">
        <div>
          <label :for="id(`kind-${index}`)">What</label>
          <select
            :id="id(`kind-${index}`)"
            v-model="change.kind"
            :aria-invalid="changeErrors[index].kind ? 'true' : undefined"
            @change="onKind(index)"
          >
            <option v-for="kind in SCENARIO_KINDS" :key="kind" :value="kind">{{ KIND_LABELS[kind] }}</option>
          </select>
          <p class="field-error">{{ changeErrors[index].kind }}</p>
        </div>
        <div>
          <label :for="id(`start-${index}`)">From</label>
          <select
            :id="id(`start-${index}`)"
            v-model="change.start"
            :aria-invalid="changeErrors[index].start ? 'true' : undefined"
            :aria-describedby="id(`start-${index}-error`)"
          >
            <option v-for="t in starts" :key="t" :value="t">{{ t }}</option>
          </select>
          <p :id="id(`start-${index}-error`)" class="field-error">{{ changeErrors[index].start }}</p>
        </div>
        <div>
          <label :for="id(`end-${index}`)">Until</label>
          <select
            :id="id(`end-${index}`)"
            v-model="change.end"
            :aria-invalid="changeErrors[index].end ? 'true' : undefined"
            :aria-describedby="id(`end-${index}-error`)"
          >
            <option v-for="t in ends" :key="t" :value="t">{{ t }}</option>
          </select>
          <p :id="id(`end-${index}-error`)" class="field-error">{{ changeErrors[index].end }}</p>
        </div>
        <div>
          <label :for="id(`percent-${index}`)">Share of the load (%)</label>
          <input
            :id="id(`percent-${index}`)"
            v-model="change.percent"
            type="text"
            inputmode="numeric"
            autocomplete="off"
            :aria-invalid="changeErrors[index].percent ? 'true' : undefined"
            :aria-describedby="id(`percent-${index}-error`)"
          />
          <p :id="id(`percent-${index}-error`)" class="field-error">{{ changeErrors[index].percent }}</p>
        </div>
        <div v-if="change.kind === 'shift_load'">
          <label :for="id(`shift-${index}`)">Move by (minutes, negative = earlier)</label>
          <input
            :id="id(`shift-${index}`)"
            v-model="change.shiftMinutes"
            type="text"
            inputmode="text"
            autocomplete="off"
            :aria-invalid="changeErrors[index].shiftMinutes ? 'true' : undefined"
            :aria-describedby="id(`shift-${index}-error`)"
          />
          <p :id="id(`shift-${index}-error`)" class="field-error">{{ changeErrors[index].shiftMinutes }}</p>
        </div>
      </div>

      <fieldset class="days" :aria-describedby="id(`days-${index}-error`)">
        <legend>Days</legend>
        <label v-for="day in WEEKDAYS" :key="day" class="day">
          <input v-model="change.days" type="checkbox" :value="day" />
          {{ DAY_LABELS[day] }}
        </label>
      </fieldset>
      <p :id="id(`days-${index}-error`)" class="field-error">{{ changeErrors[index].days }}</p>

      <button v-if="draft.changes.length > 1" type="button" class="link" @click="removeChange(index)">
        Remove change {{ index + 1 }}
      </button>
    </fieldset>

    <button type="button" class="secondary" :disabled="draft.changes.length >= MAX_CHANGES" @click="addChange">
      Add a change
    </button>
    <span v-if="draft.changes.length >= MAX_CHANGES" class="muted"> (at most {{ MAX_CHANGES }})</span>

    <div class="field">
      <label :for="id('note')">Note (optional)</label>
      <textarea
        :id="id('note')"
        v-model="draft.note"
        rows="3"
        :maxlength="NOTE_MAX_LENGTH"
        :aria-invalid="errors.note ? 'true' : undefined"
        :aria-describedby="id('note-error')"
      />
      <p :id="id('note-error')" class="field-error">{{ errors.note }}</p>
    </div>

    <p class="form-actions">
      <button type="submit" :disabled="busy">{{ busy ? 'Saving…' : submitLabel }}</button>
      <button type="button" class="link" :disabled="busy" @click="emit('cancel')">Cancel</button>
    </p>
  </form>
</template>
