import { NavLink } from 'react-router-dom'
import './maintenance.css'
import { T } from './texts'

/** Links between the two lists of Údržba; `aria-current` marks the open one. */
export function MaintenanceViews() {
  return (
    <nav aria-label={T.views.label} className="tabs risk-views">
      <NavLink to="/maintenance" end>
        {T.views.risks}
      </NavLink>
      <NavLink to="/maintenance/recommendations">{T.views.recommendations}</NavLink>
    </nav>
  )
}
