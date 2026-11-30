import type { Recommendation } from './recommendationApi'
import type { Risk } from './riskApi'

/** An alert for soiling; tests override what they need. */
export const risk = (over: Partial<Risk> = {}): Risk => ({
  id: 'r1',
  installationId: 'i1',
  installationName: 'FVE Nitra',
  day: '2026-11-29',
  risk: 0.8069,
  riskThreshold: 0.45,
  likelyCause: 'Soiling',
  probabilities: { none: 0.1931, soiling: 0.7442, shading: 0.0475, stringOutage: 0, derating: 0.0152, inverterFault: 0 },
  modelVersion: '20261130-random_forest-ee0e0640',
  assessedAt: '2026-11-30T04:30:12.123456+00:00',
  ...over,
})

/** A proposed check by the customer for the alert `risk()`; `updatedAt` has microseconds, as the API sends them. */
export const recommendation = (over: Partial<Recommendation> = {}): Recommendation => ({
  id: 'rec1',
  installationId: 'i1',
  installationName: 'FVE Nitra',
  assessmentId: 'r1',
  day: '2026-11-29',
  state: 'Proposed',
  action: 'CustomerCheck',
  rule: 'LowCostCheck',
  likelyCause: 'Soiling',
  risk: 0.8069,
  riskThreshold: 0.45,
  modelVersion: '20261130-random_forest-ee0e0640',
  alertProbability: 0.14,
  dailyEnergyKwh: 21.5,
  rainExpected: false,
  plannedVisitOn: null,
  expectedLossKwh: 1.8,
  expectedLossEur: 0.23,
  costEur: 4.2,
  benefitEur: 0.11,
  netBenefitEur: -4.09,
  dueOn: '2026-12-05',
  priority: 'Low',
  rationale: 'Model vyhodnotil riziko 0,81. Samostatný zásah sa neoplatí.',
  createdAt: '2026-11-30T04:30:12.123456+00:00',
  updatedAt: '2026-11-30T04:30:12.123456+00:00',
  decidedAt: null,
  decidedBy: null,
  rejectionReason: null,
  ticketId: null,
  ...over,
})
