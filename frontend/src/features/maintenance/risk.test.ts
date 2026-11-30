import { describe, expect, it } from 'vitest'
import { dailySeries, isAlert, isOutdated, rankedClasses } from './risk'
import { risk } from './testData'

describe('isAlert', () => {
  it('follows the decision of the service, not the rounded numbers', () => {
    expect(isAlert(risk())).toBe(true)
    // The service compares the unrounded risk: 0.44996 is below the threshold but is shown as 0.45.
    expect(isAlert(risk({ risk: 0.45, likelyCause: null }))).toBe(false)
  })
})

describe('isOutdated', () => {
  // 23:30 UTC on November 30 is already December 1 in Bratislava, so the last finished day is November 30.
  const lateEvening = new Date('2026-11-30T23:30:00Z')

  it.each([
    ['2026-11-30', false],
    ['2026-11-29', true],
  ])('compares %s with the last finished day in Bratislava', (day, outdated) => {
    expect(isOutdated(day, lateEvening)).toBe(outdated)
  })

  it('works across the end of a year', () => {
    expect(isOutdated('2026-12-31', new Date('2027-01-01T12:00:00Z'))).toBe(false)
    expect(isOutdated('2026-12-30', new Date('2027-01-01T12:00:00Z'))).toBe(true)
  })
})

describe('rankedClasses', () => {
  it('returns all six classes as numbers, the highest first', () => {
    const classes = rankedClasses({ none: '0.1931', soiling: 0.7442, shading: 0.0475, stringOutage: 0, derating: 0.0152, inverterFault: 0 })
    expect(classes.map((c) => c.key)).toEqual(['soiling', 'none', 'shading', 'derating', 'stringOutage', 'inverterFault'])
    expect(classes[1].value).toBe(0.1931)
  })
})

describe('dailySeries', () => {
  it('fills the days without an assessment with gaps, also over a change of the clocks', () => {
    const series = dailySeries([
      risk({ day: '2026-10-24', risk: 0.2 }),
      risk({ day: '2026-10-27', risk: '0.5', riskThreshold: 0.6 }),
    ])
    expect(series.map((p) => p.day)).toEqual(['2026-10-24', '2026-10-25', '2026-10-26', '2026-10-27'])
    expect(series.map((p) => p.risk)).toEqual([0.2, null, null, 0.5])
    // Another model version may have another threshold; a gap keeps the last known one.
    expect(series.map((p) => p.threshold)).toEqual([0.45, 0.45, 0.45, 0.6])
    expect(series[1].cause).toBeNull()
  })

  it('is empty without assessments', () => {
    expect(dailySeries([])).toEqual([])
  })
})
