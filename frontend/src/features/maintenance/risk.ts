import type { FaultCause, Probabilities, Risk } from './riskApi'

/** Calendar of the evaluated days (the same as in the API). */
const ZONE = 'Europe/Bratislava'
const DAY_MS = 24 * 3600 * 1000

/**
 * The service compares the unrounded risk with the threshold and sends a cause only for an alert. Comparing the rounded
 * numbers again would turn 0.44996 (shown as 0.45) into an alert.
 */
export const isAlert = (risk: Pick<Risk, 'likelyCause'>) => risk.likelyCause !== null

/** Days as UTC midnights, so a change of the clocks cannot skip or repeat one. */
const toTime = (day: string) => Date.parse(`${day}T00:00:00Z`)
const toDay = (time: number) => new Date(time).toISOString().slice(0, 10)

/** True when the assessment is older than the last finished local day, e.g. because later days had too little data. */
export function isOutdated(day: string, now: Date = new Date()): boolean {
  const parts = Object.fromEntries(
    new Intl.DateTimeFormat('en-US', { timeZone: ZONE, year: 'numeric', month: '2-digit', day: '2-digit' })
      .formatToParts(now)
      .map((part) => [part.type, part.value]),
  )
  return day < toDay(toTime(`${parts.year}-${parts.month}-${parts.day}`) - DAY_MS)
}

export type ClassKey = keyof Probabilities

const CLASS_ORDER: readonly ClassKey[] = ['none', 'soiling', 'shading', 'stringOutage', 'derating', 'inverterFault']

/** All classes of the model, the highest value first; equal values keep the order of the model. */
export function rankedClasses(probabilities: Probabilities): { key: ClassKey; value: number }[] {
  return CLASS_ORDER.map((key) => ({ key, value: Number(probabilities[key]) })).sort((a, b) => b.value - a.value)
}

export interface RiskPoint {
  day: string
  /** Null on a day without an assessment. */
  risk: number | null
  /** Another model version may have another threshold; a gap keeps the last known one. */
  threshold: number
  cause: FaultCause | null
}

/** One point per calendar day from the first to the last assessment (`items` are oldest first). */
export function dailySeries(items: readonly Risk[]): RiskPoint[] {
  if (items.length === 0) return []
  const byDay = new Map(items.map((item) => [item.day, item]))
  const points: RiskPoint[] = []
  let threshold = Number(items[0].riskThreshold)
  for (let time = toTime(items[0].day); time <= toTime(items[items.length - 1].day); time += DAY_MS) {
    const day = toDay(time)
    const item = byDay.get(day)
    if (item) threshold = Number(item.riskThreshold)
    points.push({ day, risk: item ? Number(item.risk) : null, threshold, cause: item?.likelyCause ?? null })
  }
  return points
}
