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
