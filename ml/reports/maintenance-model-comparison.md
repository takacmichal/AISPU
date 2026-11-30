# Porovnanie modelov predikcie porúch (#468)

Dataset ADR #461 (#465): 35157 riadkov pole × replika × deň, 23 príznakov, cieľ = porucha so stratou ≥ 5 % v nasledujúcich 14 dňoch. Delenie: 5 foldov `GroupKFold` podľa poľa; v každom tréning do 2024-06-16 a test od 2024-07-01 na poliach, ktoré model nevidel. Seed 42. Výsledky na syntetických poruchách sú optimistické (ADR #187); reálne epizódy sú nižšie.

| Fold | Tréningové riadky | Testovacie riadky | Testovacie polia |
|---|---|---|---|
| 1 | 20397 | 1761 | 73, 84, 92, 98 |
| 2 | 20424 | 1788 | 58, 63, 70, 85 |
| 3 | 20512 | 1872 | 55, 56, 71, 93 |
| 4 | 20351 | 1739 | 214, 218, 69, 74 |
| 5 | 21760 | 1436 | 213, 52, 61 |

## Klasifikácia (priemer ± smerodajná odchýlka cez foldy)

| Model | Accuracy | Macro F1 | PR-AUC rizika | ROC-AUC rizika | Tréning [s] |
|---|---|---|---|---|---|
| Baseline (najčastejšia trieda) | 0,816 ± 0,051 | 0,174 ± 0,013 | 0,184 ± 0,051 | 0,500 ± 0,000 | 0,0 ± 0,0 |
| Random Forest | 0,863 ± 0,048 | 0,368 ± 0,045 | 0,599 ± 0,107 | 0,782 ± 0,054 | 1,5 ± 0,1 |
| HistGradientBoosting | 0,848 ± 0,052 | 0,348 ± 0,053 | 0,552 ± 0,123 | 0,723 ± 0,083 | 10,3 ± 0,2 |

Riziko = 1 − P(`none`). PR-AUC náhodného modelu je podiel rizikových dní (0,185). Accuracy je zavádzajúca: baseline, ktorý vždy povie `none`, dosiahne 0,816 (ADR #193).

## F1 po triedach (všetky testovacie riadky foldov spolu)

| Trieda | Riadky | Baseline (najčastejšia trieda) | Random Forest | HistGradientBoosting |
|---|---|---|---|---|
| `none` | 7007 | 0,898 | 0,921 | 0,913 |
| `soiling` | 811 | 0,000 | 0,737 | 0,703 |
| `shading` | 273 | 0,000 | 0,350 | 0,351 |
| `string_outage` | 274 | 0,000 | 0,000 | 0,000 |
| `derating` | 63 | 0,000 | 0,110 | 0,220 |
| `inverter_fault` | 168 | 0,000 | 0,000 | 0,000 |

## Matica zámen: Random Forest (riadok = skutočnosť, stĺpec = predikcia)

| | `none` | `soiling` | `shading` | `string_outage` | `derating` | `inverter_fault` |
|---|---|---|---|---|---|---|
| `none` | 6692 | 292 | 17 | 0 | 6 | 0 |
| `soiling` | 145 | 660 | 6 | 0 | 0 | 0 |
| `shading` | 209 | 1 | 63 | 0 | 0 | 0 |
| `string_outage` | 269 | 5 | 0 | 0 | 0 | 0 |
| `derating` | 57 | 1 | 1 | 0 | 4 | 0 |
| `inverter_fault` | 148 | 20 | 0 | 0 | 0 | 0 |

## Regresia straty v nasledujúcich 14 dňoch (doplnková metrika MAE)

Cieľ `loss_next` = priemerná denná strata energie v dňoch d + 1 až d + 14. MAE je v percentuálnych bodoch, celkovo a len na dňoch, keď porucha prichádza.

| Model | MAE [p. b.] | MAE pred poruchou [p. b.] | Tréning [s] |
|---|---|---|---|
| Baseline (priemer) | 2,38 ± 0,26 | 6,65 ± 1,16 | 0,0 ± 0,0 |
| Random Forest | 2,30 ± 0,28 | 5,61 ± 1,36 | 3,6 ± 0,2 |
| HistGradientBoosting | 2,29 ± 0,34 | 5,85 ± 1,33 | 1,4 ± 0,0 |

## Výber modelu

Pravidlo: najvyššie priemerné macro F1 cez foldy, PR-AUC rizika ako kontrola. Vybraný je **Random Forest**: macro F1 0,368 oproti 0,348 (HistGradientBoosting), PR-AUC rizika 0,599 oproti 0,552. Prah rizika pre upozornenie 0,45 (najvyššie binárne F1 0,589 na testovacích riadkoch). Na odhad straty: HistGradientBoosting (nižšie MAE).

Zhodnotenie:

- Random Forest je lepší v macro F1 aj v PR-AUC rizika a trénuje sa 6,7× rýchlejšie ako HistGradientBoosting.
- Najlepšie rozpoznaná porucha je `soiling` (F1 0,737): postupné zhoršovanie je v trende pomeru `r` viditeľné dni až týždne vopred.
- HistGradientBoosting je lepší pri `derating` (0,220); rozdiel je na malom počte riadkov.
- `string_outage`, `inverter_fault`: F1 0 pri oboch modeloch. Tieto poruchy vznikajú náhle a pred začiatkom nemajú v dátach predzvesť (ADR #461, analýza #466); ostávajú na detekciu podvýroby a alarm stavu striedača.
- Odhad straty: MAE pred poruchou 5,85 p. b. oproti 6,65 p. b. baseline (12 % menej).

## Reálne epizódy DKASC (polia mimo tréningu)

Random Forest natrénovaný na všetkých syntetických riadkoch, riziko na 5483 dňoch 9 polí s reálnymi epizódami (dni v epizóde vynechané). Upozornenie = riziko ≥ 0,45 v 14 dňoch pred začiatkom. Upozornených epizód: 9 z 13 pozorovateľných (14 spolu). Falošné upozornenia: 9,8 % dní bez blížiacej sa epizódy. PR-AUC 0,100 pri podiele rizikových dní 0,032.

| Pole | Začiatok | Dní | Medián pomeru | Dní pred začiatkom | Max. riziko | Predstih [dni] |
|---|---|---|---|---|---|---|
| 212 | 2023-10-29 | 193 | 0,01 | 14 | 0,156 | – |
| 59 | 2024-02-06 | 330 | 0,00 | 14 | 0,436 | – |
| 64 | 2024-04-27 | 11 | 0,01 | 14 | 0,395 | – |
| 67 | 2023-01-01 | 27 | 0,00 | 0 | – | – |
| 72 | 2024-04-25 | 48 | 0,71 | 13 | 0,562 | 12 |
| 72 | 2024-06-21 | 16 | 0,58 | 9 | 0,584 | 9 |
| 72 | 2024-07-25 | 9 | 0,61 | 14 | 0,643 | 12 |
| 72 | 2024-09-07 | 21 | 0,56 | 14 | 0,617 | 12 |
| 72 | 2024-10-23 | 7 | 0,68 | 14 | 0,412 | – |
| 90 | 2023-04-29 | 53 | 0,71 | 14 | 0,717 | 13 |
| 90 | 2023-07-04 | 53 | 0,73 | 13 | 0,773 | 13 |
| 106 | 2024-11-23 | 22 | 0,60 | 14 | 0,846 | 14 |
| 79 | 2023-06-26 | 8 | 0,60 | 14 | 0,532 | 6 |
| 68 | 2024-12-10 | 17 | 0,71 | 14 | 0,705 | 13 |

## Najdôležitejšie príznaky (Random Forest, impurity importance)

| Príznak | Dôležitosť |
|---|---|
| `r_med_30` | 0,084 |
| `r_med_7` | 0,076 |
| `r_slope_30` | 0,069 |
| `r_min_7` | 0,069 |
| `doy_cos` | 0,067 |
| `r_day` | 0,067 |
| `age_years` | 0,066 |
| `days_since_rain` | 0,066 |
| `doy_sin` | 0,060 |
| `kwp` | 0,055 |

> Desert Knowledge Australia Centre. 29/11/2026. Download Data. Alice Springs. http://dkasolarcentre.com.au/historical-data/download, date accessed: 29/11/2026. Desert Knowledge Australia, the Australian Government, the Northern Territory Government and the project managers, Ekistica do not endorse, and accept no legal liability whatsoever arising from, or connected to, the outcomes and conclusions associated with the use of data from the Desert Knowledge Australia Solar Centre.
