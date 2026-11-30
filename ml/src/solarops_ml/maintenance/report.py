"""Markdown report of the model comparison (issue #468), in Slovak like the other ML reports."""

from __future__ import annotations

from typing import Any

from solarops_ml.maintenance.analysis import CLASS_ORDER

NAMES = {
    "most_frequent": "Baseline (najčastejšia trieda)",
    "mean": "Baseline (priemer)",
    "random_forest": "Random Forest",
    "hist_gradient_boosting": "HistGradientBoosting",
}
DKASC_NOTE = (
    "Desert Knowledge Australia Centre. 29/11/2026. Download Data. Alice Springs. "
    "http://dkasolarcentre.com.au/historical-data/download, date accessed: 29/11/2026. "
    "Desert Knowledge Australia, the Australian Government, the Northern Territory Government "
    "and the project managers, Ekistica do not endorse, and accept no legal liability whatsoever "
    "arising from, or connected to, the outcomes and conclusions associated with the use of data "
    "from the Desert Knowledge Australia Solar Centre."
)


def _num(value: float, digits: int = 3) -> str:
    if value != value:  # NaN
        return "–"
    return f"{value:.{digits}f}".replace(".", ",")


def _ms(block: dict[str, float], digits: int = 3) -> str:
    return f"{_num(block['mean'], digits)} ± {_num(block['std'], digits)}"


def _assessment(result: dict[str, Any]) -> list[str]:
    """Short findings computed from the numbers (no hand-written claims that could go stale)."""
    c, sel, reg = result["classification"], result["selection"], result["regression"]
    best, other = sel["classifier"], sel["runner_up"]
    f1 = {n: {k: v["f1"] for k, v in c[n]["pooled"]["per_class"].items()} for n in (best, other)}
    faults = [k for k in CLASS_ORDER if k != "none"]
    strong = max(faults, key=lambda k: f1[best][k])
    better_other = [k for k in faults if f1[other][k] > f1[best][k] + 0.02]
    zero = [k for k in faults if f1[best][k] == 0 and f1[other][k] == 0]
    speed = c[other]["fit_seconds"]["mean"] / max(c[best]["fit_seconds"]["mean"], 1e-9)
    base_mae = reg["mean"]["mae_pp_fault_ahead"]["mean"]
    loss_mae = reg[sel["loss_regressor"]]["mae_pp_fault_ahead"]["mean"]
    out = [
        "Zhodnotenie:",
        "",
        f"- {NAMES[best]} je lepší v macro F1 aj v PR-AUC rizika a trénuje sa "
        f"{_num(speed, 1)}× {'rýchlejšie' if speed >= 1 else 'pomalšie'} ako {NAMES[other]}.",
        f"- Najlepšie rozpoznaná porucha je `{strong}` (F1 {_num(f1[best][strong])}): postupné "
        "zhoršovanie je v trende pomeru `r` viditeľné dni až týždne vopred.",
    ]
    if better_other:
        listed = ", ".join(f"`{k}` ({_num(f1[other][k])})" for k in better_other)
        out.append(f"- {NAMES[other]} je lepší pri {listed}; rozdiel je na malom počte riadkov.")
    if zero:
        listed = ", ".join(f"`{k}`" for k in zero)
        out.append(
            f"- {listed}: F1 0 pri oboch modeloch. Tieto poruchy vznikajú náhle a pred začiatkom "
            "nemajú v dátach predzvesť (ADR #461, analýza #466); ostávajú na detekciu podvýroby "
            "a alarm stavu striedača."
        )
    out.append(
        f"- Odhad straty: MAE pred poruchou {_num(loss_mae, 2)} p. b. oproti {_num(base_mae, 2)} "
        f"p. b. baseline ({_num(100 * (1 - loss_mae / base_mae), 0)} % menej)."
    )
    return out


def render(result: dict[str, Any]) -> str:
    c = result["classification"]
    sel = result["selection"]
    best, other = sel["classifier"], sel["runner_up"]
    cfg = result["config"]
    lines = [
        "# Porovnanie modelov predikcie porúch (#468)",
        "",
        f"Dataset ADR #461 (#465): {result['rows']} riadkov pole × replika × deň, "
        f"{len(result['features'])} príznakov, cieľ = porucha so stratou ≥ 5 % v nasledujúcich "
        "14 dňoch. Delenie: "
        f"{cfg['n_splits']} foldov `GroupKFold` podľa poľa; v každom tréning do {cfg['train_end']} "
        f"a test od {cfg['test_start']} na poliach, ktoré model nevidel. Seed {cfg['seed']}. "
        "Výsledky na syntetických poruchách sú optimistické (ADR #187); reálne epizódy sú nižšie.",
        "",
        "| Fold | Tréningové riadky | Testovacie riadky | Testovacie polia |",
        "|---|---|---|---|",
    ]
    for i, fold in enumerate(result["folds"], start=1):
        arrays = ", ".join(fold["test_arrays"])
        lines.append(f"| {i} | {fold['train_rows']} | {fold['test_rows']} | {arrays} |")

    lines += [
        "",
        "## Klasifikácia (priemer ± smerodajná odchýlka cez foldy)",
        "",
        "| Model | Accuracy | Macro F1 | PR-AUC rizika | ROC-AUC rizika | Tréning [s] |",
        "|---|---|---|---|---|---|",
    ]
    for name, block in c.items():
        f = block["folds"]
        lines.append(
            f"| {NAMES[name]} | {_ms(f['accuracy'])} | {_ms(f['macro_f1'])} | "
            f"{_ms(f['risk_pr_auc'])} | {_ms(f['risk_roc_auc'])} | {_ms(block['fit_seconds'], 1)} |"
        )
    prevalence = c[best]["pooled"]["risk_prevalence"]
    lines += [
        "",
        f"Riziko = 1 − P(`none`). PR-AUC náhodného modelu je podiel rizikových dní "
        f"({_num(prevalence)}). Accuracy je zavádzajúca: baseline, ktorý vždy povie `none`, "
        f"dosiahne {_num(c['most_frequent']['folds']['accuracy']['mean'])} (ADR #193).",
        "",
        "## F1 po triedach (všetky testovacie riadky foldov spolu)",
        "",
        "| Trieda | Riadky | " + " | ".join(NAMES[n] for n in c) + " |",
        "|---|---|" + "---|" * len(c),
    ]
    for cls in CLASS_ORDER:
        support = c[best]["pooled"]["per_class"][cls]["support"]
        scores = " | ".join(_num(c[n]["pooled"]["per_class"][cls]["f1"]) for n in c)
        lines.append(f"| `{cls}` | {support} | {scores} |")

    lines += [
        "",
        f"## Matica zámen: {NAMES[best]} (riadok = skutočnosť, stĺpec = predikcia)",
        "",
        "| | " + " | ".join(f"`{k}`" for k in CLASS_ORDER) + " |",
        "|---|" + "---|" * len(CLASS_ORDER),
    ]
    for cls, row in zip(CLASS_ORDER, c[best]["pooled"]["confusion"], strict=True):
        lines.append(f"| `{cls}` | " + " | ".join(str(v) for v in row) + " |")

    reg = result["regression"]
    lines += [
        "",
        "## Regresia straty v nasledujúcich 14 dňoch (doplnková metrika MAE)",
        "",
        "Cieľ `loss_next` = priemerná denná strata energie v dňoch d + 1 až d + 14. MAE je v "
        "percentuálnych bodoch, celkovo a len na dňoch, keď porucha prichádza.",
        "",
        "| Model | MAE [p. b.] | MAE pred poruchou [p. b.] | Tréning [s] |",
        "|---|---|---|---|",
    ]
    for name, block in reg.items():
        lines.append(
            f"| {NAMES[name]} | {_ms(block['mae_pp'], 2)} | "
            f"{_ms(block['mae_pp_fault_ahead'], 2)} | {_ms(block['fit_seconds'], 1)} |"
        )

    f_best, f_other = c[best]["folds"], c[other]["folds"]
    lines += [
        "",
        "## Výber modelu",
        "",
        f"Pravidlo: {sel['rule']}. Vybraný je **{NAMES[best]}**: macro F1 "
        f"{_num(f_best['macro_f1']['mean'])} oproti {_num(f_other['macro_f1']['mean'])} "
        f"({NAMES[other]}), PR-AUC rizika {_num(f_best['risk_pr_auc']['mean'])} oproti "
        f"{_num(f_other['risk_pr_auc']['mean'])}. Prah rizika pre upozornenie "
        f"{_num(sel['risk_threshold'], 2)} (najvyššie binárne F1 "
        f"{_num(sel['risk_threshold_f1'])} na testovacích riadkoch). Na odhad straty: "
        f"{NAMES[sel['loss_regressor']]} (nižšie MAE).",
    ]

    lines += ["", *_assessment(result)]

    if "real" in result:
        real = result["real"]
        lines += [
            "",
            "## Reálne epizódy DKASC (polia mimo tréningu)",
            "",
            f"{NAMES[real['model']]} natrénovaný na všetkých syntetických riadkoch, riziko na "
            f"{real['rows']} dňoch 9 polí s reálnymi epizódami (dni v epizóde vynechané). "
            f"Upozornenie = riziko ≥ {_num(real['threshold'], 2)} v 14 dňoch pred začiatkom. "
            f"Upozornených epizód: {real['episodes_alerted']} z {real['episodes_observable']} "
            f"pozorovateľných ({len(real['episodes'])} spolu). Falošné upozornenia: "
            f"{_num(100 * real['false_alert_share'], 1)} % dní bez blížiacej sa epizódy. "
            f"PR-AUC {_num(real['risk_pr_auc'])} pri podiele rizikových dní "
            f"{_num(real['risk_prevalence'])}.",
            "",
            "| Pole | Začiatok | Dní | Medián pomeru | Dní pred začiatkom | Max. riziko | "
            "Predstih [dni] |",
            "|---|---|---|---|---|---|---|",
        ]
        for e in real["episodes"]:
            risk = _num(e["max_risk_before"]) if e["max_risk_before"] is not None else "–"
            lead = e["alert_lead_days"] if e["alert_lead_days"] is not None else "–"
            lines.append(
                f"| {e['array_id']} | {e['start']} | {e['days']} | {_num(e['median_ratio'], 2)} "
                f"| {e['days_observed_before']} | {risk} | {lead} |"
            )

    if "feature_importance" in result:
        top = list(result["feature_importance"].items())[:10]
        lines += [
            "",
            "## Najdôležitejšie príznaky (Random Forest, impurity importance)",
            "",
            "| Príznak | Dôležitosť |",
            "|---|---|",
            *[f"| `{name}` | {_num(value)} |" for name, value in top],
        ]
    lines += ["", f"> {DKASC_NOTE}", ""]
    return "\n".join(lines)
