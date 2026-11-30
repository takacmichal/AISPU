# solarops-ml

ML služba SolarOps (FastAPI). Spustenie: `uv run uvicorn solarops_ml.api:app --reload --port 8000`.

Testy a lint (rovnako ako CI `ml.yml`): `uv run pytest`, `uv run ruff check .`, `uv run ruff format --check .`.

## Simulátor striedačov (`solarops_ml.simulator`, issue #94)

Generuje 5-minútovú telemetriu FVE podľa ingest kontraktu (ADR #185, `docs/adr/assets/spike-185-telemetry.schema.json`, `schemaVersion 1.0`, dávky po max. 288 čítaní, `source: "simulator"`) z polohy, polohy slnka (čistá numpy/pandas, bez pvlib), sezóny a oblačnosti (AR(1) proces). Výstup je reprodukovateľný cez `--seed`. `installationId` sa berie z `--installation-id` (inak sa odvodí od zariadenia); musí to byť inštalácia, v ktorej je invertor `--device-id` zaregistrovaný, inak ingest odmietne dáta. Poruchy sú opísané v samostatnej časti nižšie. Labely (`expected_power_w`, `fault_active`, `fault_type`) idú do samostatného CSV, nie do ingest payloadu. Orientácia panelov (`tilt`, `azimuth`) sa berie z `locations.toml` (0 = juh, 180 = sever).

```bash
cd ml
uv run python -m solarops_ml.simulator --location alice_springs --start 2024-06-20 --end 2024-06-22 \
    --seed 42 --fault power_drop,2024-06-20T02:00,2024-06-20T05:00,0.5 \
    --out data/sim/alice.json --labels-out data/sim/alice_labels.csv
```

Simulátor vie namiesto náhodnej oblačnosti použiť **skutočné hodinové počasie** (`--weather`, súbor z `solarops_ml.weather fetch`). Každá hodina má potom tvar krivky z čistej oblohy, ale výšku podľa ožiarenia na rovine panelov z počasia. Teplota a oblačnosť sú tiež z počasia. Hodinový priemer výroby tak zodpovedá fyzikálnemu baseline predikcie (#106): zdravá elektráreň nespúšťa falošné alarmy podvýroby a vložená porucha áno. Pre elektráreň mimo `locations.toml` sú `--lat`/`--lon`, `--tilt`, `--azimuth` a `--dc-ac-ratio`. Takto plní demo skript `scripts/demo/reset-demo.py` výrobu (#188):

```bash
cd ml
uv run python -m solarops_ml.weather fetch --lat 48.31 --lon 18.08 --start 2026-10-09 --end 2026-11-08 \
    --source archive --format csv --out data/sim/nitra-weather.csv
uv run python -m solarops_ml.simulator --lat 48.31 --lon 18.08 --tilt 35 --azimuth 0 \
    --capacity-kwp 9.9 --dc-ac-ratio 0.99 --weather data/sim/nitra-weather.csv \
    --start 2026-10-09T00:00Z --end 2026-11-08T00:00Z --seed 188 --out data/sim/nitra.json
```

### Injekcia porúch (`solarops_ml.simulator.faults`, ADR #187, issue #464)

Porucha je transformácia výstupu bez poruchy. `severity` je vždy veľkosť straty (0..1):

| Typ | Účinok | Parametre (`--fault`) |
|---|---|---|
| `power_drop` | celý výkon × (1 − `severity`) (pre vyhodnotenie detekcie #118) | – |
| `soiling` | strata rastie o `rate` za deň až po strop `severity`; koniec = čistenie alebo dážď | `rate=0.002` |
| `shading` | jeden string stratí `severity` každý deň v okne `center` ± `hours`/2 (lokálny čas) | `string=N`, `center=12`, `hours=3` |
| `string_outage` | jeden string nedodáva nič, elektráreň stratí 1/N | `string=N` |
| `derating` | AC limit klesne na (1 − `severity`) menovitého výkonu, keď je modul teplejší ako 65 °C; stav `THROTTLED` | – |
| `inverter_fault` | stav `FAULT`, `errorCode` ≠ 0, výkon 0 | – |

`string=N` je číslovaný od 1 ako stringy v telemetrii. `--sample-faults EVENTS_PER_YEAR` vygeneruje poruchy ako Poissonov proces podľa `--seed` (pomer typov soiling 35 %, shading 20 %, string_outage 20 %, derating 15 %, inverter_fault 10 %; trvania a parametre podľa ADR #187; poruchy sa neprekrývajú). Pri `--weather` so zrážkami končí soiling prvým dňom s dažďom ≥ 5 mm a epizódy kratšie ako 20 dní sa zahodia. ADR uvádza ~0,6 poruchy na elektráreň a rok; pre tréningové dáta sa dáva viac. Náhodné poruchy sa nevyhýbajú poruchám z `--fault`, preto sa tieto dve voľby nemajú kombinovať. `--fault-events-out` zapíše tabuľku `fault_labels` (`fault_id`, `device_id`, `type`, `start`, `end`, `severity`, `source`).

```bash
uv run python -m solarops_ml.simulator --location alice_springs --start 2024-01-01 --end 2024-04-01 \
    --fault shading,2024-02-01T00:00,2024-02-20T00:00,0.5,string=2,center=15,hours=3 --strings 4 \
    --out data/sim/shading.json --fault-events-out data/sim/shading_faults.csv

uv run python -m solarops_ml.simulator --location alice_springs --start 2024-01-01 --end 2024-04-01 \
    --strings 4 --seed 7 --sample-faults 6 \
    --out data/sim/alice.json --labels-out data/sim/alice_labels.csv \
    --fault-events-out data/sim/alice_faults.csv
```

Na nameranú výrobu (napr. hodinové dáta DKASC) sa tie isté poruchy vložia funkciou `inject_faults` (Python API). Funkcia vráti `power_w` s poruchou, `expected_power_w`, `fault_active` a `fault_type`. Chýbajúce merania ostanú chýbať. `derating` potrebuje teplotu modulu `cell_temp_c`.

## Dataset pre prediktívnu údržbu (`solarops_ml.maintenance`, issue #465, ADR #461)

Z ročných súborov DKASC (`ml/data/dkasc/Alice_Springs_2023.csv` a `_2024.csv`, stiahnuté ručne zo stránky DKASC po vyplnení formulára, v gite nie sú) vznikne denný dataset pole × deň s vloženými poruchami:

```bash
cd ml
uv run python -m solarops_ml.maintenance dataset --data-dir data/dkasc --out data/maintenance/dataset.parquet \
    --hourly-out data/dkasc/hourly.parquet   # predvolené: --seed 42 --events-per-year 6 --replicas 3
```

1. **Čistenie** (`dkasc.py`): duplicitné časy a prázdne riadky preč, záporný výkon (vlastná spotreba merača v noci) na 0, kW → W, lokálny čas (UTC+9:30) → UTC, 5 minút → hodina (aspoň 9 z 12 vzoriek, inak prázdna hodina). Počty riadkov pred a po každom kroku sú v reporte. `--hourly-out` zapíše hodinovú výrobu vo formáte `hour_start_utc, array_id, power_w` (vstup `prediction build-table`).
2. **Očakávaný výkon** (`expected.py`): medián výkonu ostatných zdravých polí na kWp × kWp poľa × kalibrácia podľa mesiaca a hodiny dňa, naučená len z tréningového obdobia (do `--calibration-end`, predvolene 2024-06-16).
3. **Poruchy:** `sample_faults` a `inject_faults` (#464) na 19 zdravých poliach, 3 repliky s rôznym seedom, zrážky a teplota z meteostanice DKASC.
4. **Riadok** (`dataset.py`): príznaky dňa `d` len z údajov do konca dňa `d` (`FEATURES`: pomer `r` skutočnej a očakávanej výroby a jeho trendy, najhoršie hodiny, výpadky, teplo, dážď, kWp, vek, sezóna); `target` = typ poruchy, ktorá v dňoch `d + 1` až `d + 14` spôsobí dennú stratu ≥ 5 %, inak `none`. Dni, keď už platí pravidlo podvýroby ADR #194, sa vynechajú. `loss_today` a `fault_today` sú len na analýzu, nie príznaky.

Výstup: `dataset.parquet` (stĺpce `array_id`, `replica`, `local_date`, príznaky, `target`, `loss_today`, `fault_today`) a `dataset-report.json` (kroky čistenia, počty vložených porúch, vylúčené dni, triedy, SHA-256 vstupov). S predvolenými parametrami: 35 157 riadkov, `none` 82,6 %, `soiling` 8,0 %, `shading` 3,6 %, `string_outage` 3,4 %, `inverter_fault` 1,5 %, `derating` 0,9 %.

**Analýza a vizualizácie (#466):** notebook `notebooks/466-data-analysis.ipynb` ukazuje kroky čistenia s počtami, rozdelenie tried, štatistiky a korelácie príznakov a dva grafy (vývoj `r` pri jednotlivých typoch porúch, korelačná matica). Grafy ukladá aj do `docs/zadanie-2/img/` pre dokumentáciu. Tabuľky a dáta za grafmi počíta `solarops_ml.maintenance.analysis` (testované v CI). matplotlib a Jupyter sú v skupine `experiment`, ktorú produkčný image ani CI neinštalujú:

```bash
uv run --group experiment jupyter nbconvert --to notebook --execute --inplace notebooks/466-data-analysis.ipynb
uv sync   # potom vráti prostredie na predvolené skupiny (LightGBM z experiment skupiny na macOS potrebuje libomp)
```

### Porovnanie modelov predikcie porúch (#468)

```bash
uv run python -m solarops_ml.maintenance compare   # ~1,5 min; --trees/--iterations zmenšia modely
```

Random Forest a HistGradientBoosting (scikit-learn, hlavná závislosť) proti baseline „najčastejšia trieda“, s váhami tried, na 5 foldoch `GroupKFold` podľa poľa (repliky poľa spolu) a v každom s tréningom do 2024-06-16 a testom od 2024-07-01 (ADR #461). Metriky: accuracy, macro F1, F1 po triedach, matica zámen, PR-AUC a ROC-AUC rizika (1 − P(`none`)). Doplnkovo regresia `loss_next` (priemerná strata v nasledujúcich 14 dňoch) s MAE v p. b. Vybraný model (najvyššie macro F1) sa natrénuje na všetkých syntetických riadkoch a vyhodnotí na reálnych epizódach 9 polí DKASC (`episodes.py`: pomer k ostatným poliam pod 0,85 aspoň 7 dní; binárne, s predstihom upozornenia).

Výsledok: `reports/maintenance-model-comparison.md` a `.json`. Vybraný je Random Forest: macro F1 0,368 oproti 0,348, PR-AUC rizika 0,599 oproti 0,552 (prevalencia 0,185), soiling F1 0,74. Náhle poruchy (`string_outage`, `inverter_fault`) majú F1 0, nemajú predzvesť. Na reálnych epizódach model upozornil na 9 z 13 pozorovateľných (všetky postupné poklesy okrem jedného, 6 až 14 dní vopred), úplné výpadky nie.

### Uloženie modelu a endpoint rizika (#469)

```bash
uv run python -m solarops_ml.maintenance train          # porovnanie + tréning vybraného modelu, ~1,5 min
uv run python -m solarops_ml.maintenance list           # verzie, * = aktuálna
uv run python -m solarops_ml.maintenance use <verzia>   # rollback (bežiacu službu treba reštartovať)
```

`train` zopakuje porovnanie z #468 na tom istom datasete (metriky v metadátach tak vždy patria k uloženým dátam), vybraný model natrénuje na všetkých riadkoch a uloží ho ako aktuálnu verziu. Artefakt: `ml/data/models/maintenance/<YYYYMMDD>-<model>-<hash dát 8>/` (v `.gitignore`; základ `ml/data/models` mení `SOLAROPS_MODEL_DIR` alebo `--model-dir`) s `model.joblib` (Random Forest, ~50 MB) a `metadata.json` podľa ADR #198: SHA-256 artefaktu a dát, git commit a `git_dirty`, seed, hyperparametre, delenie, metriky vrátane reálnych epizód, prah, verzie knižníc a predošlá verzia. Verzie sa neprepisujú. Na nasadenie sa trénuje len z čistého gitu (`git_dirty: false`, inak `train` vypíše varovanie).

Služba pred načítaním overí SHA-256, verziu scikit-learn a zoznam príznakov, až potom súbor načíta. joblib je pickle: kontrolný súčet odhalí poškodený súbor, nie útočníka, ktorý prepíše aj metadáta, preto sa načítava len z dôveryhodného adresára. Po zmene verzie scikit-learn treba model pretrénovať.

`POST /v1/maintenance/risk` (kontrakt v `solarops_ml.maintenance.api`, OpenAPI na `/docs`):

```bash
curl -s localhost:8000/v1/maintenance/risk -H 'Content-Type: application/json' -d '{
  "installationId": "7f3c2d9e-1b4a-4c55-9a1e-2d6f0b8e1a10", "localDate": "2024-03-01",
  "features": {"rDay": 0.93, "rMed7": 0.93, "rMin7": 0.92, "rMed30": 0.95, "rSlope14": -0.002,
    "rSlope30": -0.002, "under95Share": 0.6, "under85Share": 0, "rHourMin": 0.9,
    "rHourMinLocalH": 8, "worstWindowRatio": 0.98, "zeroHours": 0, "hotRatio": 1, "hotHours": 0,
    "cellTempMaxC": 55, "daysSinceRain": 60, "rain7DMm": 0, "ghiKwhM2": 6.5, "validHours": 10,
    "kwp": 5.5, "ageYears": 8}}'
```

- **Vstup:** príznaky jedného lokálneho dňa s rovnakou definíciou ako v `daily_features` (popis každého poľa je v OpenAPI). `doy_sin` a `doy_cos` dopočíta služba z `localDate`. `null` môžu byť len `rMed7`, `rMin7`, `rMed30`, `rSlope14` a `rSlope30` (krátka história). `daysSinceRain` je najviac 365 (aj keď je dátum dažďa neznámy), `validHours` aspoň 4.
- **Výstup:** `installationId`, `localDate`, `modelVersion`, `probabilities` (6 tried), `risk` = 1 − P(`none`), `riskThreshold` (prah verzie, teraz 0,45) a `likelyCause` = najpravdepodobnejšia porucha, pod prahom `null`.
- **Chyby** (`application/problem+json`): 422 pri neplatnom vstupe, 503 ak model chýba, nedá sa stiahnuť, je poškodený alebo nesedí verzia scikit-learn či zoznam príznakov. Ďalšia požiadavka načítanie skúsi znova. Náhradný model neexistuje. Na ostatné endpointy ani `/health` chýbajúci model nemá vplyv.
- **Obmedzenia:** dni s otvoreným alarmom podvýroby (ADR #194) treba preskočiť, v tréningu nie sú. Pravdepodobnosti sú nadhodnotené, lebo porúch je v dátach viac ako v skutočnosti (ADR #461). Tréning pokrýva len polia s 5,0 až 6,3 kWp a vekom 6 až 16 rokov v Alice Springs, inde model extrapoluje.

**Príznaky počíta backend:** `DailyFeatureBuilder` (C#, #471) musí dávať to isté ako `daily_features`. Stráži to `tests/test_feature_parity.py` a C# test na spoločnom súbore `tests/SolarOps.Api.Tests/Unit/Maintenance/daily-features.json`. Po zámernej zmene príznakov ho obnov cez `UPDATE_FEATURE_FIXTURE=1 uv run pytest tests/test_feature_parity.py`, uprav C# kód a pretrénuj model.

**Odkiaľ sa model berie:** image obsahuje len kód a závislosti, model nie (ADR #201, bod 3).

| Prostredie | Zdroj |
|---|---|
| Azure (`SOLAROPS_MODEL_STORE_URL` je nastavená) | súkromný Blob kontajner, `maintenance-risk/<SOLAROPS_MAINTENANCE_MODEL_VERSION>/`. Služba ho stiahne pri štarte cez managed identity (`AZURE_CLIENT_ID`), bez kľúčov. Ak to zlyhá, zapíše varovanie a predikcia výroby beží ďalej. |
| Lokálne (premenná chýba) | `ml/data/models/maintenance/` a `current.json`, načíta sa pri prvej požiadavke |

Nahratie verzie a rollback v Azure sú v [`infra/README.md`](../infra/README.md). V lokálnom kontajneri sa adresár s modelom pripojí na čítanie (príkaz z adresára `ml/`):

```bash
docker build -t solarops-ml .
docker run --rm -p 8000:8000 -v "$PWD/data/models/maintenance:/app/data/models/maintenance:ro" solarops-ml
```

## Historické počasie (`solarops_ml.weather`)

Sťahuje počasie z [Open-Meteo](https://open-meteo.com) podľa ADR #180 a #189:

- **Historical Forecast API** (`historical-forecast-api.open-meteo.com/v1/forecast`; archivované predpovede, od 2022, rovnaké modely a premenné ako Forecast API na serving; **tímové rozhodnutie pre trénovacie dáta**, issue #180) alebo
  **Historical Weather API / archive** (ERA5 reanalýza, od 1940, oneskorenie cca 5 dní).
  `--source auto` (predvolené) zvolí historical-forecast pre začiatok od 2022-01-01, inak archive.
- Rozlíšenie hodinové (predvolené, join podľa ADR #189) alebo `--resolution minutely_15` (len historical-forecast, stredná Európa).
- Požiadavky idú vždy s `timezone=UTC`, `timeformat=unixtime`, `wind_speed_unit=ms`.
- Dlhé obdobia sa delia po mesiacoch, medzi volaniami je pauza (≥ 0,25 s), 429/5xx/sieťové chyby sa opakujú s exponenciálnym čakaním (rešpektuje `Retry-After`). Free tier: 600 volaní/min, 10 000/deň, **len nekomerčne**.
- Cache: `ml/data/weather/cache/<source>/<resolution>/lat<..>_lon<..>/<od>_<do>.parquet` (adresár `ml/data/` je v `.gitignore`, dá sa zmeniť cez `SOLAROPS_DATA_DIR` alebo `--data-dir`). Mesiace končiace menej ako 7 dní pred dneškom sa necachujú (dáta sa ešte môžu meniť).

```bash
cd ml
uv run python -m solarops_ml.weather locations                       # lokality z config/locations.toml
uv run python -m solarops_ml.weather fetch --location kosice --start 2024-01-01 --end 2024-12-31
uv run python -m solarops_ml.weather fetch --lat 48.72 --lon 21.26 --start 2024-06-20 --end 2024-06-21 \
    --source archive --format csv --out data/weather/kosice.csv
uv run python -m solarops_ml.weather fetch-all --start 2024-01-01 --end 2024-03-31  # všetky lokality
```

Lokality sú v `config/locations.toml` (`[locations.<meno>]` s `latitude`, `longitude`, `label`; voliteľne `tilt` a `azimuth`). Obsahuje slovenské mestá a `alice_springs` (DKA Solar Centre, -23.76 / 133.87, produkčné dáta 2023-2024). Pokrytie Historical Forecast API 2023-01-01 až 2024-12-31 bolo overené pre Alice Springs aj Košice (hodinové, bez chýbajúcich hodnôt).

**GTI (`gti_wm2`):** rovina panelu sa nastavuje cez `tilt` (0 = horizontálne, 90 = zvislo) a `azimuth` (0 = juh, -90 = východ, 90 = západ, ±180 = sever) v `locations.toml` alebo `--tilt/--azimuth`. Bez nich API počíta GTI pre horizontálnu rovinu, teda `gti_wm2` = `ghi_wm2`. Na južnej pologuli smerujú pevné panely na sever (`azimuth = 180`). Skutočná geometria DKA zatiaľ nie je zadaná. Orientácia je súčasťou kľúča cache.

### Formát dát (`solarops-weather-2`)

Zmena oproti `solarops-weather-1`: pribudol stĺpec `gti_wm2`. Cache je v podadresári `cache/solarops-weather-2/`, staré súbory sa nepoužijú.

Výstup: `data/weather/<lokalita>_<od>_<do>_<source>_<resolution>.parquet` (alebo `.csv`). Jeden riadok = jeden interval.

| stĺpec | jednotka | význam |
|---|---|---|
| `time` | UTC | časová značka riadku. Žiarenie (priemer) a zrážky (súčet) sú za **predchádzajúci** interval, teda `time` je jeho koniec (Open-Meteo „preceding hour“). Teplota, vietor a oblačnosť sú **okamžité hodnoty** v čase `time`. Parquet `timestamp[ns, tz=UTC]`, CSV ISO 8601 so `Z` |
| `ghi_wm2` | W/m² | globálne horizontálne žiarenie (`shortwave_radiation`) |
| `dni_wm2` | W/m² | priame normálové žiarenie (`direct_normal_irradiance`) |
| `dhi_wm2` | W/m² | difúzne horizontálne žiarenie (`diffuse_radiation`) |
| `gti_wm2` | W/m² | globálne žiarenie na naklonenú rovinu (`global_tilted_irradiance`, pozri GTI vyššie) |
| `cloud_cover_pct` | % | celková oblačnosť |
| `temp_air_c` | °C | teplota vzduchu 2 m |
| `wind_speed_ms` | m/s | rýchlosť vetra 10 m |
| `precipitation_mm` | mm | zrážky za interval (reset soilingu, ADR #187) |
| `latitude`, `longitude`, `elevation` | °, m | bod mriežky, ktorý API skutočne použilo (ADR #189) |
| `weather_source` | text | `historical-forecast` alebo `archive` |

Chýbajúce hodnoty (`null` z API) sú `NaN`. Parquet nesie v metadátach `solarops.attribution` a `solarops.format`.
Načítanie: `solarops_ml.weather.read_dataset(path)` vráti `DataFrame` indexovaný UTC časom.

**Atribúcia (povinná, CC BY 4.0):** Weather data by [Open-Meteo.com](https://open-meteo.com), licensed under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).

## Porovnanie modelov pre predikciu výroby (spike #191)

Experiment z ADR #191 porovnáva perzistenciu, fyzikálny baseline, lineárnu regresiu, LightGBM a malú LSTM na hodinových dátach. Keďže reálne DKASC dáta nie sú v repe (licencia, ADR #183), beh používa **syntetické dáta zo simulátora #94** – je to metodický dry-run, nie dôkaz o produkčnej presnosti. Výsledky sú v `docs/adr/assets/spike-191-results.json` a `.md`, zhrnutie v ADR #191.

Experimentálne závislosti (`lightgbm`, `scikit-learn`, `torch`) sú v samostatnej skupine, takže produkčný image a CI ich neinštalujú:

```bash
cd ml
uv sync --group experiment

# celý beh: 5 polí, 2023–2024, walk-forward + leave-one-array-out
uv run python -m solarops_ml.forecast \
    --out-json ../docs/adr/assets/spike-191-results.json \
    --out-markdown ../docs/adr/assets/spike-191-results.md

# rýchly dymový beh bez LSTM
uv run python -m solarops_ml.forecast --quick \
    --out-json /tmp/spike-191-quick.json --out-markdown /tmp/spike-191-quick.md
```

Notebook: `ml/notebooks/191-model-comparison.ipynb` (načíta vygenerovaný JSON, prípadne experiment spustí). LightGBM a PyTorch si prinášajú vlastný OpenMP runtime; `solarops_ml.forecast` preto nastavuje `OMP_NUM_THREADS=1`, aby v jednom procese nedochádzalo k deadlocku alebo segfaultu. Pri vlastnom skripte nastavte premennú pred importom knižníc:

```bash
OMP_NUM_THREADS=1 uv run python ...
```

## Detekcia podvýroby (`solarops_ml.detection`, issues #112–#114, #118)

Pravidlo z ADR #194 nad hodinovou radou skutočného a predikovaného (očakávaného) výkonu. Detektor model netrénuje ani nevolá, predikciu berie ako vstup. Hodina je platná pri dostatočnom žiarení (GHI > 50 W/m²), `P_expected >= 5 % P_rated`, pokrytí vzoriek >= 75 %, stave striedača mimo `OFF/SLEEPING/FAULT` a bez snehu; `P_expected` sa orezáva na AC limit. Podvýroba = `r = P_actual / P_expected < 0,85`; udalosť vznikne po >= 2 po sebe idúcich platných hodinách a zatvorí sa po 2 platných hodinách s `r >= 0,85`. Neplatné hodiny (noc, chýbajúce dáta) udalosť ani neprerušia, ani nepredĺžia. Pri oblačnosti >= 85 % klesá prah na 0,70 (znížená citlivosť). Závažnosť: medián `r` < 0,50 high, < 0,70 medium, inak low; udalosť dlhšia ako 72 h stupeň zvýši. Všetky prahy sú v `DetectionConfig`.

Endpoint `POST /v1/detections/underproduction` (kontrakt v `solarops_ml.detection.api`, OpenAPI na `/docs`): vstup `installationId`, `ratedPowerW`, `acLimitW?`, `points[]` (`timestamp` = koniec hodiny v UTC, `actualPowerW` alebo `null`, `expectedPowerW`, `ghiWm2?`, `cloudCoverPct?`, `snowDepthCm?`, `sampleCoverage?`, `status?`), `parameters?`, `includeHours?`; výstup `alarms[]` (`alarmId` = UUIDv5 z inštalácie a začiatku, `start`, `end`, `detectedAt`, `ongoing`, `severity`, `ticketPriority`, `medianRatio`, `estimatedLostKwh`, `reasonCode`, `reason`, `evidence[]`) a `summary` s počtom vylúčených hodín podľa dôvodu. Z 5-minútovej telemetrie hodinovú radu vyrobí `hourly_from_readings` (priemer prijatých vzoriek, chýbajúce vzorky nie sú 0 W).

Vyhodnotenie na simulovaných poruchách (40 scenárov, seed 42, optimistická horná hranica podľa ADR #187): výsledky sú v `reports/detection-eval.md` a `.json`, beh:

```bash
cd ml
uv run python -m solarops_ml.detection --seed 42 --scenarios 40 --days 14
```

## Predikcia výroby: tréning a servovanie (#30 a #31, stories #106 až #109)

Balík `solarops_ml.prediction`. Podľa ADR #191 je MVP **fyzikálny model** (PVWatts-like, NOCT teplota bunky, AC clipping). Tréning kalibruje dva parametre (`loss_factor`, `gamma_per_k`) metódou najmenších štvorcov v čistom numpy, takže servis nepotrebuje LightGBM ani scikit-learn. Súbor modelu je JSON, nie pickle. LightGBM je voliteľný challenger (`--challenger`, `uv sync --group experiment`) a nasadí sa len po schválení tímu.

### Príznaky (#106)

Jedna funkcia `build_features` slúži tréningu aj API (žiadny train/serve skew). Hodina je označená **začiatkom** (`hour_start_utc`, ADR #189); poloha slnka sa počíta v strede hodiny. Zoznam príznakov, jednotky a pravidlá sú v docstringu `solarops_ml/prediction/features.py`. Bez úniku dát: riadok používa len počasie tej istej hodiny a statické metadáta (žiadne lagy výroby, žiadna telemetrická `temperature_c`; test mení budúce riadky a kontroluje, že minulé príznaky ostanú rovnaké).

### Tréning (#107, #108)

```bash
cd ml
# offline na simulátore (#94), reprodukovateľné cez --seed
uv run python -m solarops_ml.prediction train --synthetic --start 2023-01-01 --end 2025-01-01 --seed 42
uv run python -m solarops_ml.prediction list           # verzie, * = aktuálna
uv run python -m solarops_ml.prediction use <verzia>   # rollback
```

Porovnáva sa `persistence`, `physical`, `physical_calibrated` (a `lightgbm` s `--challenger`) na **rovnakom** časovom delení (posledných `--test-days` testovacích, `--gap-days` medzera) a rovnakých riadkoch (denné hodiny, ADR #193); metriky MAE, RMSE, nMAE, wMAPE, R² sú mediánom po poliach. Výber a odôvodnenie (vrátane brány ADR #191: skill ≥ 0,20 a nMAE ≤ 6 %) sa uložia do metadát.

Artefakt: `ml/data/models/<YYYYMMDD>-<model>-<hash dát 8>/` (v `.gitignore`; zmena cez `SOLAROPS_MODEL_DIR`) s `model.json`, `metadata.json` (verzia, seed, SHA-256 dát, delenie, metriky, výber, verzie python/numpy/pandas) a `metrics.md`. `current.json` ukazuje na verziu, ktorú servis používa.

### Tréning na reálnych dátach (DKASC + Open-Meteo)

Stĺpce CSV z DKASC nie sú v ADR overené, preto sa očakávajú tri vlastné súbory, ktoré pripraví ETL:

1. **výroba** (`.csv`/`.parquet`): `hour_start_utc, array_id, power_w`. Hodinový priemer AC výkonu v W, hodina označená začiatkom v UTC (`Australia/Darwin` = UTC+9:30, lokálna polnoc = 14:30 UTC), prázdne pri menej než 9 z 12 vzoriek (ADR #183).
2. **polia** (`.csv`): `array_id, tilt, azimuth, capacity_kwp[, dc_ac_ratio]` (azimut 0 = juh, 180 = sever).
3. **počasie**: `solarops-weather-2` z `python -m solarops_ml.weather fetch` (Historical Forecast). Čas koncový sa pri načítaní posúva o -1 h.

```bash
uv run python -m solarops_ml.weather fetch --lat -23.76 --lon 133.87 --start 2023-01-01 --end 2024-12-31 --out data/weather/alice.parquet
uv run python -m solarops_ml.prediction build-table --production data/dkasc/hourly.csv --weather data/weather/alice.parquet \
    --arrays data/dkasc/arrays.csv --lat -23.76 --lon 133.87 --out data/train/table.parquet
uv run python -m solarops_ml.prediction train --table data/train/table.parquet --seed 42
```

GTI z počasia sa pri `build-table` predvolene ignoruje (platí len pre jednu rovinu); použije sa transpozícia GHI/DNI/DHI na sklon a azimut poľa (`--poa-source auto` použije GTI zo súboru). Výsledok na syntetických dátach je dôkaz pipeline, nie presnosti (ADR #191).

### Služba (#109)

`uv run uvicorn solarops_ml.api:app --port 8000`, dokumentácia na `/docs` a `/openapi.json`.

- `GET /health` -> `{"status":"ok","version":"0.1.0","modelVersion":"..."}` (503 `status: unavailable`, ak nastavený artefakt nejde načítať).
- `POST /predict` (rovnaký handler aj na `/v1/predictions/production`, ADR #196). Požiadavka podľa ADR #196: `plant` (`latitude`, `longitude`, `dcCapacityKw`, `tiltDeg`, `azimuthDeg` s 0 = juh, voliteľne `dcAcRatio`, predvolene 1,2) a `weather` (1 až 168 hodín: `timestamp` = začiatok hodiny v UTC, `ghiWm2`+`dniWm2`+`dhiWm2` alebo `gtiWm2`, `temperatureC`, voliteľne `cloudCoverPct`, `windSpeedMs`). Odpoveď: `modelVersion`, `generatedAt`, `predictions[{timestamp, expectedPowerW, expectedEnergyWh}]`.
- Chyby sú `application/problem+json` s `traceId`: 422 pri neplatnom vstupe, 503 pri nenačítanom modeli.

Bez uloženého modelu beží nekalibrovaný fyzikálny baseline (verzia `physical-baseline-<verzia kódu>`).
