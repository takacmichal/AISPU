# ADR #461: Dataset a cieľová premenná pre predikciu porúch

- Stav: Navrhnuté (výstup spiku #461, nadradené #460, zadanie č. 2)
- Dátum: 2026-11-29
- Súvisí s: [ADR #178](spike-178-dataset-vyroby.md) (dataset DKASC), [ADR #183](spike-183-kvalita-dat.md) (kvalita dát), [ADR #187](spike-187-injekcia-poruch.md) (injekcia porúch), [ADR #189](spike-189-join-vyroby-s-pocasim.md) (hodinová os), [ADR #193](spike-193-metriky.md) (metriky), [ADR #194](spike-194-definicia-podvyroby.md) (podvýroba)
- Experiment: `ml/experiments/spike_461_dkasc_dataset.py`, výsledky `ml/reports/spike-461-dkasc.json`

## Kontext

Zadanie č. 2 žiada dataset s aspoň 1 000 záznamami, jeho vyčistenie a analýzu, dva ML algoritmy, ktoré predpovedajú riziko porúch, a na ich výstupe preskriptívne opatrenia. Potrebujeme preto dáta, ktoré sú **reálne** (aby čistenie a analýza mali zmysel), a zároveň **labely porúch s príčinou** (aby model vedel navrhnúť opatrenie: čistenie, výjazd k stringu, servis striedača). Reálne dáta DKASC majú len niekoľko porúch bez známej príčiny, simulátor má labely, ale nie je čo čistiť.

## Overenie dát DKASC (2026-11-29)

Overené na stiahnutých súboroch, čísla z experimentu.

- **Stiahnutie.** Vlastný export z formulára (jedno pole, zvolené obdobie) vracia `HTTP 500` s hlavičkou prílohy, prehliadač ho odmietne (`ERR_INVALID_RESPONSE`). Fungujú **ročné súbory** všetkých polí, ktoré sú na tej istej stránke po vyplnení formulára: `Alice_Springs_2023.csv` (193,6 MB, SHA-256 `de18a4d1…dcfa05`) a `Alice_Springs_2024.csv` (216,5 MB, SHA-256 `ecd97d2f…c6d42e`). Ukladajú sa do `ml/data/dkasc/` (v `.gitignore`), v gite nie sú (licencia, ADR #178).
- **Formát.** Jeden riadok = 5 minút, stĺpec `timestamp` a stĺpce `<id zdroja>_<merač>_<veličina>`. Id zdroja je hodnota z formulára, napríklad `213` = pole 24 (Q CELLS, 6,1 kW) = merač `DKA_M16_A_Phase_II`. Tým sa vyriešil rozpor z ADR #178: názvy meračov tímu (M19 C, M15 C Phase II) sú názvy stĺpcov. M19 C je pole 38 (zdroj 59), M15 C Phase II je pole 25 (zdroj 212).
- **Jednotka.** `Active_Power` je v **kW**: maximum poľa delené jeho kWp má medián 1,00 (rozsah 0,75 až 1,16).
- **Čas.** Časové značky sú v **lokálnom čase Alice Springs** (Australia/Darwin, UTC+9:30, bez letného času): výroba vrcholí o 12:00 a o polnoci je nulová. Odvodené z profilu výroby, dokumentácia DKASC to neuvádza. ETL prevádza čas na UTC (ADR #189).
- **Rozsah.** 2023: 101 836 z 105 120 päťminútových riadkov (chýba ~11 dní, súhlasí s ADR #178), 2024: 105 381 z 105 408. Výkon má 48 polí; použiteľných je **28 pevne montovaných polí v prevádzke** (zoznam v experimente). Polia s natáčaním (Dual, Single), koncentrátory (CPV), vyradené polia a súčty areálu sa nepoužijú.
- **Noc.** 5,1 % nočných vzoriek je záporných (najmenej −0,087 kW, vlastná spotreba merača).
- **Meteostanica** (zdroj 101): GHI, difúzne žiarenie, žiarenie na naklonenú rovinu, teplota, vlhkosť a denné zrážky; chýba 2,8 až 3,9 %, rýchlosť vetra je prázdna. V rokoch 2023 a 2024 bolo 33 dní so zrážkami ≥ 5 mm a najdlhšie suché obdobie trvalo 137 dní.
- **Reálne epizódy.** Denný pomer energie poľa k mediánu ostatných polí, normalizovaný vlastným mediánom poľa, je < 0,85 aspoň 7 dní po sebe u 9 z 28 polí:

| Pole (zdroj, merač) | Epizódy | Charakter |
|---|---|---|
| 25 (212, M15 C Phase II) | 2023-10-29 až 2024-05-08 | výpadok (pomer ~0,01); ADR #178 uvádzal len január až apríl 2024 |
| 38 (59, M19 C) | od 2024-02-06 do konca 2024 | výpadok |
| 37 (64) | 2024-04-27 až 2024-05-07 | výpadok |
| 21 (67) | 2023-01-01 až 2023-01-24 | výpadok |
| 26 (72) | 7 epizód apríl až október 2024 | opakovaný pokles na 0,58 až 0,71, raz výpadok |
| 14 (90) | 2023-04-29 až 2023-08-24 | pokles na ~0,70 v zime (pravdepodobne tieň pri nízkom slnku, neoverené) |
| 11 (106), 7 (79), 20 (68) | 7 až 8 dní | krátky pokles na 0,59 až 0,74 |

Zvyšných **19 polí je bez epizódy**: 19 × 731 dní = 13 889 záznamov pole × deň.

## Zvažované možnosti

| Téma | Možnosť | Posúdenie |
|---|---|---|
| Zdroj dát | len simulátor (#94) | zamietnuté: dáta sú čisté už pri vzniku, čistenie by bolo umelé |
| | len reálne poruchy DKASC | zamietnuté ako tréning: 9 polí, ~20 epizód bez známej príčiny, 6 tried sa z toho nenaučí |
| | **zdravé reálne polia + vložené poruchy, reálne epizódy na samostatné overenie** | vybrané (ADR #187, variant C) |
| Cieľová premenná | typ práve aktívnej poruchy | zamietnuté: je to diagnostika, nie predikcia |
| | podvýroba podľa ADR #194 (strata ≥ 15 %) v nasledujúcich 14 dňoch | zamietnuté: soiling pri 0,1 až 0,3 %/deň dosiahne 15 % za 50 až 150 dní a dážď ho skôr ukončí; v odhade tvoril 0,4 až 1 % riadkov, model by ho nevidel |
| | **porucha, ktorá v nasledujúcich 14 dňoch spôsobí dennú stratu ≥ 5 %, mimo dní, keď už reaguje detektor** | vybrané |
| Očakávaný výkon | fyzikálny model z Open-Meteo (ADR #191) | odložené: sklon a azimut polí DKASC nie sú v dátach (neoverené) |
| | **peer: medián výkonu ostatných zdravých polí na kWp × kWp poľa × kalibrácia poľa podľa mesiaca a hodiny dňa** | vybrané: polia zdieľajú počasie a areál, nepotrebuje geometriu |
| Granularita | hodina | zamietnuté: horizont 14 dní = 336 krokov, rozhodnutie o údržbe sa nerobí po hodinách |
| | **pole × lokálny deň** | vybrané: zodpovedá dennému jobu v IS (#471) |
| Delenie | náhodné riadky | zamietnuté: susedné dni toho istého poľa by boli v tréningu aj teste |
| | **podľa poľa a podľa času s medzerou 14 dní** | vybrané |

## Rozhodnutie

### Dáta a čistenie

- **Tréning a test:** 19 zdravých pevných polí (zoznam v `reports/spike-461-dkasc.json`) s vloženými poruchami. **Reálne epizódy** 9 polí sa nikdy nepoužijú v tréningu, slúžia na samostatné overenie.
- **Čistenie (ETL, #465 a #466):** odstrániť duplicitné časy, záporný výkon orezať na 0, prepočítať lokálny čas na UTC, 5 minút agregovať na hodinu (priemer, hodina platí pri ≥ 9 z 12 vzoriek, ADR #183), chýbajúce meteo = neplatná hodina, vyradiť polia mimo zoznamu. Pri každom kroku sa uvedie počet riadkov pred a po.
- **Očakávaný výkon:** pre pole `i` a hodinu `t` je `expected_i(t) = median_j(P_j(t) / kWp_j) × kWp_i × c_i(mesiac, hodina dňa)`, kde `j` sú ostatné zdravé polia bez vložených porúch. Kalibrácia `c_i` sa počíta len z tréningového obdobia (pri menej ako 10 hodinách v skupine sa použije faktor hodiny dňa). Kalibrácia len podľa hodiny dňa nestačila: tenkovrstvové a strešné polia sa sezónne správajú inak a pravidlo ADR #194 na čistých dátach hlásilo 8,5 % dní; s mesiacom je to 1,8 % (v testovacom období, ktoré kalibrácia nevidí, 2,4 %). Smerodajná odchýlka denného `r` bez poruchy je 2,7 % (doplnené v #465).
- **Poruchy:** `inject_faults` (#464) na hodinovú výrobu zdravých polí. `sample_faults` so **6 poruchami na pole a rok**, **3 replikami** každého poľa (rôzny seed), 2 stringami na pole (predpoklad, DKASC počet stringov neuvádza) a zrážkami z meteostanice (lokálne dni). Teplota modulu pre derating je `T_vzduchu + G_naklonená × 25 / 800` (NOCT, rovnako ako simulátor) z meteostanice.
- 6 porúch ročne je 10-krát viac ako realistická frekvencia z ADR #187 (0,6). Je to **augmentácia** pre tréning, nie odhad reality; pravdepodobnosti modelu sú preto nadhodnotené a preskriptívna časť (#472) ich musí brať relatívne alebo prepočítať na skutočnú prevalenciu.

### Cieľová premenná

`target(pole, d)` je typ poruchy, ktorá v niektorom z dní `d + 1` až `d + 14` spôsobí **dennú stratu energie ≥ 5 %** oproti výrobe bez poruchy (ak je takých viac, tá, ktorej deň príde prvý); inak `none`. Strata sa počíta presne z `power_w` a `expected_power_w` po injekcii.

- Triedy: `none`, `soiling`, `shading`, `string_outage`, `derating`, `inverter_fault`. **Riziko** = 1 − P(`none`).
- **Dni, keď už platí pravidlo ADR #194** (aspoň 2 platné hodiny po sebe s `r < 0,85`), sa vynechajú z tréningu aj z vyhodnotenia. Tie rieši detekcia podvýroby a automatický tiket; model meria to, čo detekcia nevie: upozorniť skôr a pomenovať príčinu.
- 5 % je zámerne pod prahom 15 % z ADR #194: postupný soiling a mierne tienenie sú finančne zaujímavé (čistenie sa môže oplatiť) dávno predtým, ako ich detekcia zachytí.

### Príznaky

Len z údajov do konca dňa `d` (žiadne budúce počasie ani výroba):

- denný pomer `r_d` = skutočná / očakávaná energia platných hodín; medián a minimum `r` za 7 a 30 dní; sklon `r` za 14 a 30 dní (lineárna regresia, signál soilingu);
- podiel platných hodín dňa s `r < 0,95` a `r < 0,85`; najnižšie hodinové `r` dňa a jeho lokálna hodina; pomer `r` v najhoršom 3-hodinovom okne a vo zvyšku dňa (signál tieňa);
- počet hodín s nulovým výkonom pri GHI > 50 W/m² (výpadok);
- `r` v hodinách s teplotou modulu > 65 °C oproti ostatným hodinám, maximálna teplota vzduchu a modulu (derating);
- dni od posledného dažďa ≥ 5 mm, zrážky za 7 dní, denná energia GHI;
- kWp, vek poľa (rok inštalácie), sin a cos dňa v roku.

Nepoužívajú sa: identifikátor poľa, poradové číslo repliky a stav striedača (DKASC ho nemá; v IS sa dá doplniť neskôr).

### Delenie a vyhodnotenie

- **Podľa poľa:** 5 foldov `GroupKFold` po poliach, všetky repliky poľa sú v rovnakom folde.
- **Podľa času:** v každom folde tréning zo dní do 2024-06-16 a test od 2024-07-01 (medzera = horizont 14 dní, labely tréningu nevidia do testu). Testovacie polia sú v tréningu úplne vynechané.
- Oba algoritmy (#468) majú rovnaké foldy a seed. Metriky podľa ADR #193 a zadania: accuracy, macro F1, F1 po triedach, matica zámen, PR-AUC binárneho rizika; dolná hranica je najčastejšia trieda.
- **Reálne epizódy:** binárne (riziko vs. `none`), pretože príčinu nepoznáme; reportujú sa absolútne počty a predstih upozornenia pred začiatkom epizódy.

### Odhad veľkosti

Približný odhad z experimentu (straty sú zjednodušené, presné labely vzniknú v #465):

| Varianta | Riadky | none | soiling | string_outage | shading | derating | inverter_fault |
|---|---|---|---|---|---|---|---|
| 4 / rok, 1 replika | 12 800 | 85,3 % | 7,4 % | 3,2 % | 2,1 % | 1,4 % | 0,7 % |
| 6 / rok, 1 replika | 12 550 | 79,1 % | 11,7 % | 3,9 % | 2,1 % | 2,2 % | 1,1 % |
| 8 / rok, 1 replika | 12 322 | 75,2 % | 13,6 % | 4,5 % | 2,5 % | 2,7 % | 1,5 % |
| **6 / rok, 3 repliky** | **37 869** | 82,9 % | 8,8 % | 3,4 % | 2,1 % | 1,7 % | 1,2 % (440) |

## Dôsledky

- Požiadavka zadania (≥ 1 000 záznamov) je splnená s rezervou. Čistenie pracuje so skutočnými chybami dát a labely sú presné.
- Cieľ s prahom 5 % dopĺňa detekciu podľa ADR #194, nenahrádza ju. Detekcia a tikety zostávajú bez zmeny.
- V IS sa `r` počíta z existujúcej predikcie výroby (ADR #191), nie z peer polí. Príznaky sú relatívne (pomery, trendy), takže definícia je rovnaká, ale model trénovaný v Alice Springs nemusí sedieť na Slovensku (púšť, iné zrážky a teploty).
- `string_outage` a `inverter_fault` vznikajú náhle; 14 dní dopredu ich žiadne príznaky nenaznačia a ich recall bude nízky. Bude to v dokumentácii uvedené ako vlastnosť problému, nie chyba modelu.

## Riziká a neoverené

- Časová zóna je odvodená z profilu výroby, nie z dokumentácie DKASC.
- Počet stringov (2) je predpoklad, mení stratu pri tienení a výpadku stringu.
- Príčiny reálnych epizód sú neznáme (tieň pri poli 14 je len hypotéza).
- Peer očakávaný výkon zlyhá, ak naraz vypadne väčšina polí (výpadok areálu); ETL ich musí vylúčiť ako neplatné hodiny.
- Prah 65 °C pre derating a NOCT teplota modulu sú zjednodušenia.
- Odhad tried používa zjednodušené straty, skutočné podiely sa môžu líšiť o niekoľko percentuálnych bodov.

## Licencia a citácia DKASC

V repozitári sú len skript a súhrnné čísla, nie surové dáta ani odvodené tabuľky (limit 5 000 buniek bez súhlasu, ADR #178). Pri publikovaných údajoch z DKASC (táto ADR, report, dokumentácia #479) platí citácia a vyhlásenie:

> Desert Knowledge Australia Centre. 29/11/2026. Download Data. Alice Springs. http://dkasolarcentre.com.au/historical-data/download, date accessed: 29/11/2026.
>
> Desert Knowledge Australia, the Australian Government, the Northern Territory Government and the project managers, Ekistica do not endorse, and accept no legal liability whatsoever arising from, or connected to, the outcomes and conclusions associated with the use of data from the Desert Knowledge Australia Solar Centre.

## Zdroje

- DKASC Alice Springs, stiahnutie: https://dkasolarcentre.com.au/download?location=alice-springs ; ročné súbory: `https://solarcentre.spinifexvalley.com.au/yearly_export/Alice_Springs_<rok>.csv`
- DKASC podmienky: https://dkasolarcentre.com.au/download/terms-conditions
- Injekcia porúch: `ml/src/solarops_ml/simulator/faults.py` (#464)

## Nadväzujúce issues

- #465: ETL DKASC, peer očakávaný výkon, injekcia, príznaky a labely podľa tohto ADR.
- #466: čistenie s počtami riadkov a 2 vizualizácie.
- #468: Random Forest a HistGradientBoosting na deleniach z tohto ADR, vyhodnotenie aj na reálnych epizódach.
- #472: preskriptívna logika musí počítať s nadhodnotenými pravdepodobnosťami (augmentácia).
