import { REASON_MAX, type MaintenanceAction, type RecommendationState } from './recommendationApi'
import { HISTORY_DAYS, type FaultCause } from './riskApi'
import type { ClassKey } from './risk'

export const CAUSE_LABELS: Record<FaultCause, string> = {
  Soiling: 'Znečistenie panelov',
  Shading: 'Tienenie',
  StringOutage: 'Výpadok stringu',
  Derating: 'Obmedzenie výkonu pri prehriatí',
  InverterFault: 'Porucha striedača',
}

export const CLASS_LABELS: Record<ClassKey, string> = {
  none: 'Bez poruchy',
  soiling: CAUSE_LABELS.Soiling,
  shading: CAUSE_LABELS.Shading,
  stringOutage: CAUSE_LABELS.StringOutage,
  derating: CAUSE_LABELS.Derating,
  inverterFault: CAUSE_LABELS.InverterFault,
}

export const ACTION_LABELS: Record<MaintenanceAction, string> = {
  Monitor: 'Sledovať bez zásahu',
  RemoteDiagnostics: 'Vzdialená diagnostika alebo reštart striedača',
  CustomerCheck: 'Kontrola panelov zákazníkom zo zeme',
  PreventiveInspection: 'Preventívna prehliadka pri naplánovanom výjazde',
  PanelCleaning: 'Čistenie panelov s kontrolou',
  TechnicianVisit: 'Výjazd technika (string, konektory)',
  VegetationTrimming: 'Orez vegetácie alebo úprava tienenia',
}

export const RECOMMENDATION_STATE_LABELS: Record<RecommendationState, string> = {
  Proposed: 'Navrhnuté',
  Accepted: 'Schválené',
  Rejected: 'Zamietnuté',
}

export const RECOMMENDATION_STATE_TONES: Record<RecommendationState, 'info' | 'success' | 'muted'> = {
  Proposed: 'info',
  Accepted: 'success',
  Rejected: 'muted',
}

/** Causes the model got right in no test (ADR #462). */
export const UNVERIFIED_CAUSES: readonly FaultCause[] = ['StringOutage', 'InverterFault']

const pluralAssessments = (count: number) => (count === 1 ? 'hodnotenie' : count >= 2 && count <= 4 ? 'hodnotenia' : 'hodnotení')

/** Slovak UI strings of the maintenance screens. */
export const T = {
  risk: 'Riziko (skóre)',
  cause: 'Predpokladaná príčina',
  day: 'Deň hodnotenia',
  model: 'Verzia modelu',
  alert: 'Upozornenie',
  belowThreshold: 'Pod prahom',
  views: {
    label: 'Zobrazenie údržby',
    risks: 'Riziká',
    recommendations: 'Odporúčania',
  },
  recommendation: {
    title: 'Odporúčanie',
    subtitle: 'Odporúčané opatrenia podľa rizika poruchy, nákladov a termínu.',
    note: 'Odporúčanie vychádza z predikcie, porucha nemusí nastať. Schválením vznikne servisný tiket alebo sa doplní už otvorený.',
    stateFilter: 'Stav',
    allStates: 'Všetky',
    loading: 'Načítavam odporúčania…',
    listError: 'Odporúčania sa nepodarilo načítať.',
    error: 'Odporúčanie sa nepodarilo načítať.',
    emptyProposed: 'Žiadne odporúčanie nečaká na rozhodnutie.',
    empty: 'Filtru nezodpovedá žiadne odporúčanie.',
    noneForRisk:
      'K tomuto hodnoteniu nie je odporúčanie. Po rozhodnutí sa pre rovnakú príčinu 14 dní neodporúča nič nové a pri staršom hodnotení ho mohlo nahradiť novšie.',
    showAll: 'Zobraziť všetky odporúčania',
    source: (day: string) => `Odporúčanie z hodnotenia za ${day}`,
    cost: 'Náklad',
    expectedLoss: 'Očakávaná strata za 14 dní',
    netBenefit: 'Čistý prínos',
    dueOn: 'Termín',
    priority: 'Priorita',
    rationale: 'Zdôvodnenie',
    monitorHint: 'Sledovanie netreba schvaľovať, ďalšie hodnotenie rozhodne znova. Návrh môžete iba zamietnuť.',
    accept: 'Schváliť',
    acceptTitle: 'Schváliť odporúčanie',
    acceptMessage: (action: string, installation: string) =>
      `${action}, ${installation}. Vznikne servisný tiket alebo sa doplní už otvorený. Rozhodnutie sa nedá zmeniť.`,
    acceptedToast: 'Odporúčanie bolo schválené.',
    reject: 'Zamietnuť',
    rejectTitle: 'Zamietnuť odporúčanie',
    rejectHint: 'Rozhodnutie sa nedá zmeniť. Pre rovnakú príčinu sa 14 dní neodporučí nič nové.',
    rejectedToast: 'Odporúčanie bolo zamietnuté.',
    reason: 'Dôvod zamietnutia',
    reasonRequired: 'Uveďte dôvod zamietnutia.',
    reasonTooLong: `Dôvod môže mať najviac ${REASON_MAX} znakov.`,
    decidedAt: (when: string) => `Rozhodnuté: ${when}`,
    openTicket: 'Otvoriť servisný tiket',
    /** Why a decision was refused; the card already shows the current version. */
    stale: {
      changed: 'Odporúčanie sa medzitým zmenilo. Skontrolujte nové hodnoty a rozhodnite znova.',
      decided: 'O odporúčaní už niekto rozhodol.',
      removed: 'Odporúčanie už neexistuje, denný prepočet ho zrušil.',
      visitGone: 'Výjazd na tento deň už nie je naplánovaný. Počkajte na ďalšie hodnotenie alebo odporúčanie zamietnite.',
      unknown: 'Rozhodnutie sa nepodarilo uložiť, odporúčanie sa mohlo medzitým zmeniť. Obnovte stránku a skúste to znova.',
    },
  },
  list: {
    title: 'Údržba',
    subtitle: 'Riziko poruchy v nasledujúcich 14 dňoch, od najvyššieho.',
    scoreNote:
      'Riziko je skóre modelu od 0 do 1 na porovnanie elektrární, nie je to pravdepodobnosť poruchy. Upozornenie treba overiť.',
    installation: 'Elektráreň',
    search: 'Hľadať elektráreň',
    causeFilter: 'Príčina',
    allCauses: 'Všetky',
    outdated: 'Staršie',
    empty: 'Zatiaľ nie je vyhodnotená žiadna elektráreň.',
    emptyFiltered: 'Filtru nezodpovedá žiadna elektráreň.',
    error: 'Riziká sa nepodarilo načítať.',
  },
  detail: {
    loading: 'Načítavam hodnotenie…',
    error: 'Hodnotenie sa nepodarilo načítať.',
    notFound: 'Hodnotenie neexistuje.',
    back: 'Späť na údržbu',
    openInstallation: 'Otvoriť inštaláciu',
    subtitle: (day: string) => `Riziko poruchy v 14 dňoch po ${day}`,
    outdated: 'Toto hodnotenie nie je z posledného ukončeného dňa. Novšie dni mohli mať málo dát alebo alarm podvýroby.',
    unverified: 'Túto príčinu model pri testovaní neurčil správne ani raz, najprv ju treba overiť.',
    summary: 'Hodnotenie',
    threshold: 'Prah upozornenia',
    noCause: 'Žiadna, riziko je pod prahom',
    assessedAt: 'Vyhodnotené',
    classes: 'Pravdepodobnosti tried',
    classesNote:
      'Odhad modelu od 0 do 1. Hodnoty sú nadhodnotené, lebo v tréningových dátach je viac porúch ako v skutočnosti. Porovnávajte ich len medzi sebou.',
  },
  history: {
    title: 'Vývoj rizika',
    loading: 'Načítavam vývoj rizika…',
    error: 'Vývoj rizika sa nepodarilo načítať.',
    empty: `Za posledných ${HISTORY_DAYS} dní nie je žiadne hodnotenie.`,
    note: `Posledných ${HISTORY_DAYS} dní. Medzera v čiare je deň bez hodnotenia.`,
    label: 'Graf vývoja rizika. Šípkami vľavo a vpravo prechádzate dňami.',
    threshold: (value: string) => `Prah ${value}`,
    score: (value: string) => `Skóre ${value}`,
    causeIs: (cause: string) => `Príčina: ${cause}`,
    missing: 'Bez hodnotenia',
    summary: (count: number, from: string, to: string, min: string, max: string) =>
      `${count} ${pluralAssessments(count)} od ${from} do ${to}, najnižšie skóre ${min}, najvyššie ${max}.`,
    table: 'Zobraziť ako tabuľku',
    tableCaption: 'Riziko podľa dní',
    colDay: 'Deň',
    colScore: 'Skóre',
    colThreshold: 'Prah',
    colCause: 'Príčina',
  },
} as const
