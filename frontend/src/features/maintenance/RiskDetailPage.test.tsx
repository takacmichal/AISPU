import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { json, renderRoute, stubFetch } from '../installations/testHelpers'
import RiskDetailPage from './RiskDetailPage'
import type { Risk } from './riskApi'
import type { Recommendation } from './recommendationApi'
import { recommendation, risk } from './testData'

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'], now: new Date('2026-11-30T12:00:00Z') })
})
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

const HISTORY = [
  risk({ id: 'h1', day: '2026-11-25', risk: 0.2, likelyCause: null }),
  risk({ id: 'h2', day: '2026-11-26', risk: 0.3, likelyCause: null }),
  risk({ id: 'r1' }),
]
const render = () => renderRoute(<RiskDetailPage />, '/maintenance/risks/r1', '/maintenance/risks/:id', ['Operator'])

const RECOMMENDATIONS = '/api/maintenance/recommendations'

function stubDetail(
  detail: Risk = risk(),
  history: Risk[] | Response = HISTORY,
  recommendations: Recommendation[] | Response = [],
) {
  return stubFetch(({ path }) => {
    if (path === RECOMMENDATIONS)
      return recommendations instanceof Response
        ? recommendations
        : json({ items: recommendations, page: 1, pageSize: 100, totalCount: recommendations.length })
    if (path === '/api/maintenance/risks/r1') return json(detail)
    if (path === '/api/installations/i1/maintenance-risks')
      return history instanceof Response ? history : json({ installationId: 'i1', items: history })
  })
}

describe('RiskDetailPage', () => {
  it('shows the assessment and links the installation', async () => {
    stubDetail()
    render()
    expect(await screen.findByRole('heading', { name: 'FVE Nitra' })).toBeInTheDocument()
    expect(screen.getByText('Upozornenie')).toBeInTheDocument()
    const value = (label: string) => screen.getByText(label, { selector: 'dt' }).nextElementSibling
    expect(value('Riziko (skóre)')).toHaveTextContent('0,81')
    expect(value('Prah upozornenia')).toHaveTextContent('0,45')
    expect(value('Predpokladaná príčina')).toHaveTextContent('Znečistenie panelov')
    expect(value('Deň hodnotenia')).toHaveTextContent('29. 11. 2026')
    expect(value('Verzia modelu')).toHaveTextContent('20261130-random_forest-ee0e0640')
    expect(screen.getByRole('link', { name: 'Otvoriť inštaláciu' })).toHaveAttribute('href', '/installations/i1')
  })

  it('lists all six class probabilities from the highest, with a warning and without percentages', async () => {
    stubDetail()
    const { container } = render()
    const list = await screen.findByRole('list', { name: 'Pravdepodobnosti tried' })
    const bars = within(list).getAllByRole('progressbar')
    expect(bars.map((bar) => [bar.getAttribute('aria-label'), bar.getAttribute('aria-valuetext')])).toEqual([
      ['Znečistenie panelov', '0,744'],
      ['Bez poruchy', '0,193'],
      ['Tienenie', '0,048'],
      ['Obmedzenie výkonu pri prehriatí', '0,015'],
      ['Výpadok stringu', '0'],
      ['Porucha striedača', '0'],
    ])
    expect(screen.getByText(/sú nadhodnotené/i)).toBeInTheDocument()
    expect(container).not.toHaveTextContent('%')
  })

  it('warns about causes the model never recognised in the tests', async () => {
    stubDetail(risk({ likelyCause: 'StringOutage' }))
    const { unmount } = render()
    expect(await screen.findByText(/najprv ju treba overiť/i)).toBeInTheDocument()
    unmount()
    stubDetail()
    render()
    await screen.findByRole('heading', { name: 'FVE Nitra' })
    expect(screen.queryByText(/najprv ju treba overiť/i)).not.toBeInTheDocument()
  })

  it('says why there is no cause below the threshold and marks an old assessment', async () => {
    stubDetail(risk({ risk: 0.2, likelyCause: null, day: '2026-11-20' }))
    render()
    expect(await screen.findByText('Pod prahom')).toBeInTheDocument()
    expect(screen.getByText('Žiadna, riziko je pod prahom')).toBeInTheDocument()
    expect(screen.getByText(/nie je z posledného ukončeného dňa/i)).toBeInTheDocument()
  })

  it('tells a missing assessment from an error, which can be retried', async () => {
    stubFetch(() => new Response(null, { status: 404 }))
    const { unmount } = render()
    expect(await screen.findByText('Hodnotenie neexistuje.')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Späť na údržbu' })).toHaveAttribute('href', '/maintenance')
    unmount()

    let fail = true
    stubFetch(({ path }) => {
      if (path === '/api/maintenance/risks/r1') return fail ? new Response(null, { status: 500 }) : json(risk({ likelyCause: null }))
      return json({ installationId: 'i1', items: [] })
    })
    render()
    expect(await screen.findByRole('alert')).toHaveTextContent('Hodnotenie sa nepodarilo načítať.')
    fail = false
    await userEvent.click(screen.getByRole('button', { name: 'Skúsiť znova' }))
    expect(await screen.findByRole('heading', { name: 'FVE Nitra' })).toBeInTheDocument()
  })
})

describe('risk history', () => {
  it('draws the score on a fixed 0 to 1 axis with a gap, the threshold and a text alternative', async () => {
    const calls = stubDetail()
    const { container } = render()
    const chart = await screen.findByRole('img', { name: 'Vývoj rizika' })
    expect(chart).toHaveAccessibleDescription(/3 hodnotenia od 25. 11. 2026 do 29. 11. 2026.*najnižšie skóre 0,2, najvyššie 0,81/i)
    expect(within(chart).getByText('Prah 0,45')).toBeInTheDocument()
    expect(within(chart).getByText('1')).toBeInTheDocument()
    // 25. and 26. are connected; 27. and 28. are missing, so 29. stands alone as a point.
    const line = container.querySelector('.risk-chart__line')!.getAttribute('d')!
    expect(line.match(/M/g)).toHaveLength(2)
    expect(line.match(/L/g)).toHaveLength(1)
    expect(container.querySelectorAll('.risk-chart__point')).toHaveLength(1)
    expect(calls.find((c) => c.path.endsWith('/maintenance-risks'))?.search).toBe('?days=90')
  })

  it('can be read with the keyboard, also on a day without an assessment', async () => {
    stubDetail()
    const { container } = render()
    const plot = await screen.findByRole('group', { name: /Šípkami vľavo a vpravo/ })
    const live = container.querySelector('[aria-live="polite"]')!
    plot.focus()
    await userEvent.keyboard('{End}')
    expect(live).toHaveTextContent('29. 11. 2026. Skóre 0,81. Prah 0,45. Príčina: Znečistenie panelov')
    await userEvent.keyboard('{ArrowLeft}')
    expect(live).toHaveTextContent('28. 11. 2026. Bez hodnotenia')
    await userEvent.keyboard('{Home}')
    expect(live).toHaveTextContent('25. 11. 2026. Skóre 0,2. Prah 0,45')
    await userEvent.keyboard('{Escape}')
    expect(live).toBeEmptyDOMElement()
  })

  it('shows the value under the pointer', async () => {
    stubDetail()
    const { container } = render()
    const plot = await screen.findByRole('group', { name: /Šípkami/ })
    vi.spyOn(plot, 'getBoundingClientRect').mockReturnValue({ left: 0, width: 800 } as DOMRect)
    fireEvent.pointerMove(plot, { clientX: 790 })
    expect(container.querySelector('.area-chart__tooltip')).toHaveTextContent('0,81')
    // The line is at the top there, so the tooltip opens at the bottom; a low score is the other way round.
    expect(container.querySelector('.area-chart__tooltip')).toHaveClass('risk-chart__tooltip--low')
    fireEvent.pointerMove(plot, { clientX: 0 })
    expect(container.querySelector('.area-chart__tooltip')).toHaveTextContent('0,2')
    expect(container.querySelector('.area-chart__tooltip')).not.toHaveClass('risk-chart__tooltip--low')
    fireEvent.pointerLeave(plot)
    expect(container.querySelector('.area-chart__tooltip')).toBeNull()
  })

  it('offers the same values as a table, the newest first', async () => {
    stubDetail()
    render()
    await userEvent.click(await screen.findByText('Zobraziť ako tabuľku'))
    const rows = within(screen.getByRole('table', { name: 'Riziko podľa dní' })).getAllByRole('row').slice(1)
    expect(rows.map((row) => row.textContent)).toEqual([
      '29. 11. 20260,810,45Znečistenie panelov',
      '26. 11. 20260,30,45–',
      '25. 11. 20260,20,45–',
    ])
  })

  it('handles a single assessment, none, and a failed request without hiding the detail', async () => {
    stubDetail(risk(), [risk()])
    const single = render()
    expect(await screen.findByRole('img', { name: 'Vývoj rizika' })).toBeInTheDocument()
    expect(single.container.querySelectorAll('.risk-chart__point')).toHaveLength(1)
    expect(single.container.innerHTML).not.toContain('NaN')
    single.unmount()

    stubDetail(risk(), [])
    const none = render()
    expect(await screen.findByText('Za posledných 90 dní nie je žiadne hodnotenie.')).toBeInTheDocument()
    none.unmount()

    stubDetail(risk(), new Response(null, { status: 500 }))
    render()
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('Vývoj rizika sa nepodarilo načítať.'))
    expect(screen.getByRole('heading', { name: 'FVE Nitra' })).toBeInTheDocument()
  })
})

describe('recommendation of the assessment', () => {
  it('shows only the one that comes from this assessment', async () => {
    const calls = stubDetail(risk(), HISTORY, [
      recommendation({ id: 'other', installationId: 'i2', assessmentId: 'r9', action: 'TechnicianVisit' }),
      recommendation({ id: 'older', assessmentId: 'h2', action: 'PanelCleaning', state: 'Rejected' }),
      recommendation(),
    ])
    render()
    const card = await screen.findByRole('article', { name: /Kontrola panelov zákazníkom zo zeme/ })
    expect(within(card).getByRole('button', { name: 'Schváliť' })).toBeInTheDocument()
    expect(screen.getAllByRole('article')).toHaveLength(1)
    const search = new URLSearchParams(calls.find((c) => c.path === RECOMMENDATIONS)?.search)
    expect(Object.fromEntries(search)).toEqual({
      q: 'FVE Nitra', page: '1', pageSize: '100', sortBy: 'createdAt', sortDir: 'desc',
    })
  })

  it('says why an alert may have none, and shows nothing below the threshold', async () => {
    stubDetail()
    const alert = render()
    expect(await screen.findByText(/nie je odporúčanie/)).toHaveTextContent(/14 dní/)
    alert.unmount()

    const calls = stubDetail(risk({ risk: 0.2, likelyCause: null }))
    render()
    await screen.findByRole('img', { name: 'Vývoj rizika' })
    expect(screen.queryByRole('heading', { name: 'Odporúčanie' })).not.toBeInTheDocument()
    expect(calls.some((c) => c.path === RECOMMENDATIONS)).toBe(false)
  })

  it('does not hide the assessment when it fails', async () => {
    stubDetail(risk(), HISTORY, new Response(null, { status: 500 }))
    render()
    expect(await screen.findByRole('alert')).toHaveTextContent('Odporúčanie sa nepodarilo načítať.')
    expect(screen.getByRole('heading', { name: 'FVE Nitra' })).toBeInTheDocument()
  })
})
