import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { findItem, matchItem } from '../../auth/navigation'
import { json, problem, renderRoute, stubFetch, type Call } from '../installations/testHelpers'
import type { Recommendation } from './recommendationApi'
import RecommendationsPage from './RecommendationsPage'
import { recommendation } from './testData'

afterEach(() => {
  vi.unstubAllGlobals()
})

const LIST = '/api/maintenance/recommendations'
const render = (route = '/maintenance/recommendations') =>
  renderRoute(<RecommendationsPage />, route, '/maintenance/recommendations', ['Operator'])
const query = (call: Call | undefined) => Object.fromEntries(new URLSearchParams(call?.search))
const posts = (calls: Call[]) => calls.filter((call) => call.method === 'POST')
const page = (items: Recommendation[], totalCount = items.length) => json({ items, page: 1, pageSize: 10, totalCount })

const accepted = (over: Partial<Recommendation> = {}) =>
  recommendation({ state: 'Accepted', decidedAt: '2026-11-30T09:15:00+00:00', decidedBy: 'u1', ticketId: 't7', ...over })
const rejected = (over: Partial<Recommendation> = {}) =>
  recommendation({
    state: 'Rejected',
    decidedAt: '2026-11-30T09:15:00+00:00',
    decidedBy: 'u1',
    rejectionReason: 'Strom sa bude rúbať.',
    ...over,
  })

interface Stub {
  items?: Recommendation[]
  totalCount?: number
  decide?: (call: Call) => Response | Promise<Response>
  /** What `GET …/{id}` returns after a conflict. */
  current?: Recommendation | Response
}

function stub({ items = [recommendation()], totalCount, decide, current }: Stub = {}) {
  return stubFetch((call) => {
    if (call.method === 'POST') return decide?.(call)
    if (call.path === LIST) return page(items, totalCount)
    if (call.path === `${LIST}/rec1` && current) return current instanceof Response ? current : json(current)
  })
}

const findCard = (name = 'FVE Nitra') => screen.findByRole('article', { name: new RegExp(name) })

async function accept() {
  await userEvent.click(await screen.findByRole('button', { name: 'Schváliť' }))
  await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Schváliť' }))
}

async function reject(reason: string) {
  await userEvent.click(await screen.findByRole('button', { name: 'Zamietnuť' }))
  const dialog = await screen.findByRole('dialog')
  if (reason) await userEvent.type(within(dialog).getByLabelText(/Dôvod zamietnutia/), reason)
  await userEvent.click(within(dialog).getByRole('button', { name: 'Zamietnuť' }))
}

describe('RecommendationsPage', () => {
  it('inherits the access of Údržba and links both views', async () => {
    expect(matchItem('/maintenance/recommendations')).toBe(findItem('/maintenance'))
    stub()
    render()
    const views = await screen.findByRole('navigation', { name: 'Zobrazenie údržby' })
    expect(within(views).getByRole('link', { name: 'Riziká' })).toHaveAttribute('href', '/maintenance')
    expect(within(views).getByRole('link', { name: 'Riziká' })).not.toHaveAttribute('aria-current')
    expect(within(views).getByRole('link', { name: 'Odporúčania' })).toHaveAttribute('aria-current', 'page')
  })

  it('shows what the decision needs: action, cause, cost, loss, net benefit, date, priority and rationale', async () => {
    const calls = stub()
    render()
    const card = await findCard()
    expect(within(card).getByRole('heading', { name: 'Kontrola panelov zákazníkom zo zeme' })).toBeInTheDocument()
    expect(within(card).getByRole('link', { name: 'FVE Nitra' })).toHaveAttribute('href', '/maintenance/risks/r1')
    expect(within(card).getByText('Navrhnuté')).toBeInTheDocument()
    const value = (label: string) => within(card).getByText(label, { selector: 'dt' }).nextElementSibling!.textContent!.replace(/\s/g, ' ')
    expect(value('Predpokladaná príčina')).toBe('Znečistenie panelov')
    expect(value('Náklad')).toBe('4,20 €')
    expect(value('Očakávaná strata za 14 dní')).toBe('1,8 kWh (0,23 €)')
    expect(value('Čistý prínos')).toMatch(/^[-−]4,09 €$/)
    expect(value('Termín')).toBe('5. 12. 2026')
    expect(value('Priorita')).toBe('Nízka')
    expect(within(card).getByText(/Samostatný zásah sa neoplatí/)).toBeInTheDocument()
    // Only the proposed ones are waiting for a decision; the server orders them by the expected loss.
    expect(query(calls[0])).toEqual({ state: 'Proposed', page: '1', pageSize: '10', sortBy: 'expectedLossKwh', sortDir: 'desc' })
  })

  it('filters by state in the URL, sorts decided ones by date and pages on the server', async () => {
    const calls = stub({ totalCount: 25 })
    const { router } = render('/maintenance/recommendations?page=2')
    await findCard()
    expect(query(calls[0]).page).toBe('2')
    await userEvent.selectOptions(screen.getByLabelText('Stav'), 'Accepted')
    await waitFor(() =>
      expect(query(calls.at(-1))).toEqual({ state: 'Accepted', page: '1', pageSize: '10', sortBy: 'createdAt', sortDir: 'desc' }),
    )
    expect(router.state.location.search).toBe('?state=Accepted')
    await findCard()
    await userEvent.selectOptions(screen.getByLabelText('Stav'), 'all')
    await waitFor(() => expect(query(calls.at(-1))).not.toHaveProperty('state'))
    await findCard()
    await userEvent.click(screen.getByRole('button', { name: 'Ďalšia' }))
    await waitFor(() => expect(query(calls.at(-1)).page).toBe('2'))
  })

  it('ignores unknown values in the URL, which the API would reject', async () => {
    const calls = stub()
    render('/maintenance/recommendations?state=Maybe&page=-1')
    await findCard()
    expect(query(calls[0])).toMatchObject({ state: 'Proposed', page: '1' })
  })

  it('tells an empty list from an error, which can be retried', async () => {
    stub({ items: [] })
    const empty = render()
    expect(await screen.findByText('Žiadne odporúčanie nečaká na rozhodnutie.')).toBeInTheDocument()
    empty.unmount()

    let fail = true
    stubFetch(() => (fail ? new Response(null, { status: 500 }) : page([recommendation()])))
    render()
    expect(await screen.findByRole('alert')).toHaveTextContent('Odporúčania sa nepodarilo načítať.')
    fail = false
    await userEvent.click(screen.getByRole('button', { name: 'Skúsiť znova' }))
    expect(await findCard()).toBeInTheDocument()
  })
})

describe('accepting', () => {
  it('asks first, sends updatedAt unchanged and links the ticket', async () => {
    const calls = stub({ decide: () => json(accepted()) })
    render()
    await userEvent.click(await screen.findByRole('button', { name: 'Schváliť' }))
    const dialog = await screen.findByRole('dialog', { name: 'Schváliť odporúčanie' })
    expect(dialog).toHaveTextContent(/Kontrola panelov zákazníkom zo zeme.*FVE Nitra/)
    expect(dialog).toHaveTextContent(/nedá zmeniť/)
    await userEvent.click(within(dialog).getByRole('button', { name: 'Zrušiť' }))
    expect(posts(calls)).toEqual([])

    await accept()
    const link = await screen.findByRole('link', { name: 'Otvoriť servisný tiket' })
    expect(link).toHaveAttribute('href', '/tickets/t7')
    // A JavaScript Date would drop the microseconds and the API would answer 409.
    expect(posts(calls)).toEqual([
      { method: 'POST', path: `${LIST}/rec1/accept`, search: '', body: { updatedAt: '2026-11-30T04:30:12.123456+00:00' } },
    ])
    const card = await findCard()
    expect(within(card).getByText('Schválené')).toBeInTheDocument()
    expect(within(card).queryByRole('button')).not.toBeInTheDocument()
    expect(card).toHaveFocus()
  })

  it('sends one request while the first one is running', async () => {
    let finish!: (response: Response) => void
    const calls = stub({ decide: () => new Promise<Response>((resolve) => (finish = resolve)) })
    render()
    await accept()
    expect(screen.getByRole('button', { name: 'Schváliť' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Zamietnuť' })).toBeDisabled()
    finish(json(accepted()))
    await screen.findByRole('link', { name: 'Otvoriť servisný tiket' })
    expect(posts(calls)).toHaveLength(1)
  })

  it('does not offer it for monitoring, which can only be rejected', async () => {
    stub({ items: [recommendation({ action: 'Monitor' })] })
    render()
    const card = await findCard()
    expect(within(card).getByRole('heading', { name: 'Sledovať bez zásahu' })).toBeInTheDocument()
    expect(within(card).getByText(/Sledovanie netreba schvaľovať/)).toBeInTheDocument()
    expect(within(card).queryByRole('button', { name: 'Schváliť' })).not.toBeInTheDocument()
    expect(within(card).getByRole('button', { name: 'Zamietnuť' })).toBeInTheDocument()
  })
})

describe('rejecting', () => {
  it('requires a reason and shows it afterwards', async () => {
    const calls = stub({ decide: () => json(rejected()) })
    render()
    await reject('   ')
    const dialog = screen.getByRole('dialog')
    expect(within(dialog).getByRole('alert')).toHaveTextContent('Uveďte dôvod zamietnutia.')
    expect(posts(calls)).toEqual([])

    await userEvent.type(within(dialog).getByLabelText(/Dôvod zamietnutia/), ' Strom sa bude rúbať. ')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Zamietnuť' }))
    const card = await findCard()
    expect(await within(card).findByText('Strom sa bude rúbať.')).toBeInTheDocument()
    expect(within(card).getByText('Zamietnuté')).toBeInTheDocument()
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(card).toHaveFocus()
    expect(posts(calls)).toEqual([
      {
        method: 'POST',
        path: `${LIST}/rec1/reject`,
        search: '',
        body: { updatedAt: '2026-11-30T04:30:12.123456+00:00', reason: 'Strom sa bude rúbať.' },
      },
    ])
  })

  it('refuses a reason over 1000 characters before sending it', async () => {
    const calls = stub()
    render()
    await userEvent.click(await screen.findByRole('button', { name: 'Zamietnuť' }))
    const dialog = await screen.findByRole('dialog')
    await userEvent.click(within(dialog).getByLabelText(/Dôvod zamietnutia/))
    await userEvent.paste('x'.repeat(1001))
    await userEvent.click(within(dialog).getByRole('button', { name: 'Zamietnuť' }))
    expect(within(dialog).getByRole('alert')).toHaveTextContent('Dôvod môže mať najviac 1000 znakov.')
    expect(posts(calls)).toEqual([])
  })

  it('shows validation errors of the server at the field and keeps the text', async () => {
    stub({
      decide: () =>
        new Response(JSON.stringify({ status: 400, title: 'x', errors: { Reason: ['Dôvod je povinný.'] } }), {
          status: 400,
          headers: { 'Content-Type': 'application/problem+json' },
        }),
    })
    render()
    await reject('Nie')
    const dialog = screen.getByRole('dialog')
    expect(await within(dialog).findByText('Dôvod je povinný.')).toBeInTheDocument()
    expect(within(dialog).getByLabelText(/Dôvod zamietnutia/)).toHaveValue('Nie')
  })
})

describe('errors of a decision', () => {
  const conflict = () => problem(409, 'English text of the server.')

  it('shows the new version after a change by the daily evaluation and sends its updatedAt', async () => {
    const changed = recommendation({ action: 'PanelCleaning', costEur: 540, updatedAt: '2026-12-01T04:30:00.654321+00:00' })
    let first = true
    const calls = stub({
      current: changed,
      decide: () => {
        if (!first) return json(accepted({ action: 'PanelCleaning' }))
        first = false
        return conflict()
      },
    })
    render()
    await accept()
    const card = await findCard()
    expect(await within(card).findByRole('alert')).toHaveTextContent(/medzitým zmenilo/)
    expect(within(card).getByRole('heading', { name: 'Čistenie panelov s kontrolou' })).toBeInTheDocument()
    expect(screen.queryByText(/English text/)).not.toBeInTheDocument()

    await accept()
    await screen.findByRole('link', { name: 'Otvoriť servisný tiket' })
    expect(posts(calls).at(-1)?.body).toEqual({ updatedAt: '2026-12-01T04:30:00.654321+00:00' })
    expect(within(card).queryByRole('alert')).not.toBeInTheDocument()
  })

  it('shows the decision of somebody else with its ticket', async () => {
    stub({ decide: conflict, current: accepted() })
    render()
    await reject('Nie')
    const card = await findCard()
    expect(await within(card).findByRole('alert')).toHaveTextContent('O odporúčaní už niekto rozhodol.')
    expect(within(card).getByRole('link', { name: 'Otvoriť servisný tiket' })).toHaveAttribute('href', '/tickets/t7')
    expect(within(card).queryByRole('button')).not.toBeInTheDocument()
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('explains an inspection without its visit', async () => {
    const inspection = recommendation({ action: 'PreventiveInspection', plannedVisitOn: '2026-12-02' })
    stub({ items: [inspection], decide: conflict, current: inspection })
    render()
    await accept()
    expect(await within(await findCard()).findByRole('alert')).toHaveTextContent(/Výjazd na tento deň už nie je naplánovaný/)
  })

  it('says that the daily evaluation removed it, also when the decision itself returns 404', async () => {
    const gone = () => new Response(null, { status: 404 })
    stub({ decide: conflict, current: gone() })
    const first = render()
    await accept()
    const card = await findCard()
    expect(await within(card).findByRole('alert')).toHaveTextContent(/už neexistuje/)
    expect(within(card).queryByRole('button')).not.toBeInTheDocument()
    first.unmount()

    stub({ decide: gone })
    render()
    await reject('Nie')
    expect(await within(await findCard()).findByRole('alert')).toHaveTextContent(/už neexistuje/)
  })

  it('asks to reload the page when the current state cannot be loaded', async () => {
    stub({ decide: conflict, current: new Response(null, { status: 500 }) })
    render()
    await accept()
    expect(await within(await findCard()).findByRole('alert')).toHaveTextContent(/Obnovte stránku/)
  })

  it('shows other errors in Slovak and allows another try', async () => {
    stub({ decide: () => problem(403, 'Forbidden by policy.') })
    const first = render()
    await accept()
    const card = await findCard()
    expect(await within(card).findByRole('alert')).toHaveTextContent('Na túto akciu nemáte oprávnenie.')
    expect(within(card).getByRole('button', { name: 'Schváliť' })).toBeEnabled()
    first.unmount()

    stub({ decide: () => problem(500, 'Stack trace') })
    render()
    await reject('Nie')
    const dialog = screen.getByRole('dialog')
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('Na serveri nastala chyba.')
    expect(within(dialog).getByLabelText(/Dôvod zamietnutia/)).toHaveValue('Nie')
  })
})
