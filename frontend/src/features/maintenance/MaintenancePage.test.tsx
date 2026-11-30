import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { canAccess, findItem, matchItem, menuItems, ROLES } from '../../auth/navigation'
import { json, renderRoute, stubFetch, type Call } from '../installations/testHelpers'
import MaintenancePage from './MaintenancePage'
import { risk } from './testData'

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'], now: new Date('2026-11-30T12:00:00Z') })
})
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

const page = (items: unknown[], totalCount = items.length) => json({ items, page: 1, pageSize: 20, totalCount })
const render = (route = '/maintenance') => renderRoute(<MaintenancePage />, route, '/maintenance', ['Operator'])
const query = (call: Call | undefined) => Object.fromEntries(new URLSearchParams(call?.search))

function stubList(items: unknown[] = [risk()], totalCount?: number) {
  return stubFetch(({ path }) => (path === '/api/maintenance/risks' ? page(items, totalCount) : undefined))
}

describe('access', () => {
  it('is in the Servis menu only for Admin and Operator, and the detail inherits the rule', () => {
    const item = findItem('/maintenance')!
    expect(item).toMatchObject({ label: 'Údržba', group: 'Servis' })
    expect(ROLES.filter((role) => canAccess(item, [role]))).toEqual(['Admin', 'Operator'])
    expect(menuItems(['Technician']).map((i) => i.path)).not.toContain('/maintenance')
    expect(matchItem('/maintenance/risks/r1')).toBe(item)
  })
})

describe('MaintenancePage', () => {
  it('shows the installation, score, cause, day and model, the highest risk first', async () => {
    const calls = stubList()
    render()

    const row = (await screen.findByRole('link', { name: 'FVE Nitra' })).closest('tr')!
    expect(within(row).getByRole('link', { name: 'FVE Nitra' })).toHaveAttribute('href', '/maintenance/risks/r1')
    expect(row).toHaveTextContent('0,81')
    expect(within(row).getByText('Upozornenie')).toBeInTheDocument()
    expect(within(row).getByText('Znečistenie panelov')).toBeInTheDocument()
    expect(within(row).getByText('29. 11. 2026')).toBeInTheDocument()
    expect(within(row).getByText('20261130-random_forest-ee0e0640')).toBeInTheDocument()
    expect(within(row).queryByText('Staršie')).not.toBeInTheDocument()
    expect(query(calls[0])).toEqual({ page: '1', pageSize: '20', sortBy: 'risk', sortDir: 'desc' })
    expect(screen.getByRole('columnheader', { name: 'Riziko (skóre)' })).toHaveAttribute('aria-sort', 'descending')
  })

  it('explains that the score is not a probability and shows no percentages', async () => {
    stubList()
    const { container } = render()
    await screen.findByText('FVE Nitra')
    expect(screen.getByText(/nie je to pravdepodobnosť poruchy/i)).toBeInTheDocument()
    expect(container).not.toHaveTextContent('%')
  })

  it('does not call a score below the threshold an alert, even when it is rounded up to it', async () => {
    stubList([risk({ risk: 0.45, likelyCause: null })])
    render()
    const row = (await screen.findByText('FVE Nitra')).closest('tr')!
    expect(within(row).getByText('Pod prahom')).toBeInTheDocument()
    expect(within(row).queryByText('Upozornenie')).not.toBeInTheDocument()
  })

  it('marks an assessment that is not from the last finished day', async () => {
    stubList([risk({ day: '2026-11-20' })])
    render()
    expect(await screen.findByText('Staršie')).toBeInTheDocument()
  })

  it('sends the filter, search and sorting to the server and keeps them in the URL', async () => {
    const calls = stubList()
    const { router } = render('/maintenance?page=3')
    await screen.findByText('FVE Nitra')
    expect(query(calls.at(-1)).page).toBe('3')

    await userEvent.selectOptions(screen.getByLabelText('Príčina'), 'StringOutage')
    await waitFor(() => expect(query(calls.at(-1))).toMatchObject({ cause: 'StringOutage', page: '1' }))
    await userEvent.type(screen.getByRole('searchbox', { name: 'Hľadať elektráreň' }), 'nitra')
    await waitFor(() => expect(query(calls.at(-1))).toMatchObject({ cause: 'StringOutage', q: 'nitra' }))
    await userEvent.click(screen.getByRole('button', { name: 'Deň hodnotenia' }))
    await waitFor(() => expect(query(calls.at(-1))).toMatchObject({ sortBy: 'day', sortDir: 'asc', q: 'nitra' }))
    await userEvent.click(screen.getByRole('button', { name: 'Deň hodnotenia' }))
    await waitFor(() => expect(query(calls.at(-1))).toMatchObject({ sortBy: 'day', sortDir: 'desc' }))

    expect(Object.fromEntries(new URLSearchParams(router.state.location.search))).toEqual({
      cause: 'StringOutage',
      q: 'nitra',
      sort: 'day',
      dir: 'desc',
    })
  })

  it('ignores unknown values in the URL, which the API would reject', async () => {
    const calls = stubList()
    render('/maintenance?cause=Hail&sort=secret&dir=up&page=-2')
    await screen.findByText('FVE Nitra')
    expect(query(calls[0])).toEqual({ page: '1', pageSize: '20', sortBy: 'risk', sortDir: 'desc' })
  })

  it('pages on the server', async () => {
    const calls = stubList([risk()], 45)
    render()
    await screen.findByText('FVE Nitra')
    await userEvent.click(screen.getByRole('button', { name: 'Ďalšia' }))
    await waitFor(() => expect(query(calls.at(-1)).page).toBe('2'))
  })

  it('opens the detail with Enter on a row', async () => {
    stubList()
    const { router } = render()
    const row = (await screen.findByText('FVE Nitra')).closest('tr')!
    row.focus()
    await userEvent.keyboard('{Enter}')
    expect(router.state.location.pathname).toBe('/maintenance/risks/r1')
  })

  it('tells an empty list from an empty filter', async () => {
    stubList([])
    const { unmount } = render()
    expect(await screen.findByText('Zatiaľ nie je vyhodnotená žiadna elektráreň.')).toBeInTheDocument()
    unmount()
    render('/maintenance?cause=Shading')
    expect(await screen.findByText('Filtru nezodpovedá žiadna elektráreň.')).toBeInTheDocument()
  })

  it('shows an error', async () => {
    stubFetch(() => new Response(null, { status: 500 }))
    render()
    expect(await screen.findByRole('alert')).toHaveTextContent('Riziká sa nepodarilo načítať.')
  })
})
