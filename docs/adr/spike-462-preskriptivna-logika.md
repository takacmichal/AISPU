# ADR #462: Rozhodovacia logika preskriptívnych opatrení

- Stav: Navrhnuté (výstup spiku #462, nadradené #460, zadanie č. 2)
- Dátum: 2026-11-30
- Súvisí s: [ADR #461](spike-461-dataset-predikcia-poruch.md) (cieľ modelu), [ADR #187](spike-187-injekcia-poruch.md) (poruchy a ich trvanie), [ADR #194](spike-194-definicia-podvyroby.md) (podvýroba), #469 (endpoint rizika), #471 (denné hodnotenie)
- Experiment: `ml/experiments/spike_462_risk_calibration.py`, výsledky `ml/reports/spike-462-calibration.json` (potrebuje kód z #468)

## Kontext

Model denne vráti riziko poruchy v nasledujúcich 14 dňoch, pravdepodobnosti príčin a pri riziku aspoň 0,45 aj predpokladanú príčinu. Treba z toho vybrať opatrenie, zdôvodniť ho nákladmi, rizikom, časom a prioritou a nechať ho schváliť človekom (#473).

Dve veci bránia priamemu výpočtu „riziko × strata“:

1. V dátach je asi 10-krát viac porúch ako v realite (ADR #461) a Random Forest sa učí s vyváženými triedami. Jeho riziko preto nie je pravdepodobnosť.
2. Služba nevracia veľkosť straty.

## Zistenia

### Riziko ako pravdepodobnosť

Merané na poliach a dňoch, ktoré model nevidel (8 596 riadkov, foldy z #468), a na reálnych epizódach 9 polí DKASC (5 483 dní). Pri reálnom výskyte majú riadky s poruchou váhu 0,1.

| Dáta | Skutočný podiel | Priemerné riziko modelu | Po korekcii podielov tried |
|---|---:|---:|---:|
| Testovacie riadky, výskyt ako v datasete | 18,5 % | 30,2 % | 6,2 % |
| Testovacie riadky, reálny výskyt | 2,2 % | 25,1 % | 0,4 % |
| Reálne epizódy | 3,2 % | 24,5 % | 0,2 % |

Model riziko nadhodnocuje. Štandardná korekcia podielov tried ho zas príliš zníži, preto sa nepoužije. Poradie je však užitočné a podiel skutočných porúch pod prahom a nad ním sa na oboch zdrojoch takmer zhoduje:

| Riziko modelu | Testovacie riadky, reálny výskyt | Reálne epizódy |
|---|---:|---:|
| pod 0,45 | 1,1 % | 1,8 % |
| **aspoň 0,45** | **14,3 %** | **14,1 %** |

Jemnejšie pásma sa nepoužijú. Pri riziku aspoň 0,8 bol podiel 38 % na syntetických dátach, ale len 3,7 % na reálnych (27 dní).

### Príčina

Z 883 riadkov so zachytenou poruchou bola príčina správna v 92 %: soiling 701 zo 713, shading 100 zo 106, derating 10 z 18. **Výpadok stringu (0 z 21) a porucha striedača (0 z 25) neboli určené správne ani raz**, lebo nemajú predzvesť (ADR #461). Také upozornenie treba najprv overiť.

### Straty a ekonomika

Priemerná denná strata v nasledujúcich 14 dňoch podľa skutočnej triedy: soiling 5,82 %, shading 4,33 %, string_outage 18,21 %, derating 2,56 %, inverter_fault 8,12 %. Platí pre syntetické poruchy a 2 stringy na pole.

Koľko kWh očakávanej **dennej** výroby treba, aby čistý prínos bol nula (predvolené parametre nižšie, príčina je istá):

| Opatrenie a príčina | Porucha príde so 14 % | Porucha je potvrdená |
|---|---:|---:|
| Čistenie panelov, soiling | 10 299 | 1 442 |
| Výjazd technika, string_outage | 9 164 | 1 283 |
| Úprava tienenia, shading | 15 188 | 2 126 |
| Kontrola zákazníkom, soiling alebo shading | 360 | 50 |
| Preventívna prehliadka pri výjazde, soiling | 429 | 60 |
| Vzdialená diagnostika, string_outage | 1 676 | 235 |

Domáca elektráreň s výkonom 9,9 kWp vyrobí v slnečnom období približne 45 kWh denne. **Samostatný platený zásah sa jej len na základe predikcie energeticky neoplatí, ani keby bola porucha istá.** Pri veľkých elektrárňach sú hodnoty v tabuľke len dolná hranica: použitý cenník je pre domáce riešenia do 10 kW a čistenie veľkej elektrárne by stálo viac.

## Zvažované možnosti

| Možnosť | Posúdenie |
|---|---|
| A. Pevné pravidlo: príčina → opatrenie | zamietnuté: ignoruje náklady, pri 14 % úspešnosti by znamenalo zbytočné výjazdy |
| B. Len čistý prínos z rizika modelu | zamietnuté: riziko nie je pravdepodobnosť |
| C. Len čistý prínos z kalibrovaného podielu | korektné, ale domáce elektrárne by dostali takmer vždy „sledovať“ a upozornenie by nikto neoveril |
| **D. Čistý prínos z kalibrovaného podielu a lacné overenie upozornenia** | **vybrané:** drahý zásah len pri kladnom prínose, inak overenie s pevným limitom nákladov |

Pri D sa overuje aj vtedy, keď je jeho energetický prínos záporný. Je to **prevádzkové rozhodnutie**: overenie za 12,50 € pri úspešnosti 14 % stojí asi 89 € na jednu blížiacu sa poruchu. Pokrýva aj to, čo vzorec neoceňuje (bezpečnosť, záruka, spokojnosť zákazníka). Systém preto záporný prínos neskrýva a uvedie ho v zdôvodnení.

## Rozhodnutie

### Katalóg opatrení

| Opatrenie (`MaintenanceAction`) | Druh | Kedy prichádza do úvahy | Náklad | Termín |
|---|---|---|---:|---|
| `Monitor`: sledovať bez zásahu | – | pri očakávanom daždi alebo keď nevyhovuje nič iné | 0 € | ďalšie denné hodnotenie |
| `RemoteDiagnostics`: vzdialená diagnostika alebo reštart striedača | overenie | string_outage, derating, inverter_fault | 12,50 € | do 2 dní |
| `CustomerCheck`: zákazník zo zeme skontroluje panely a tienenie | overenie | soiling, shading | 4,20 € | do 5 dní |
| `PreventiveInspection`: preventívna prehliadka pri naplánovanom výjazde | overenie | všetky príčiny, ak má elektráreň výjazd do 14 dní | 12,50 € | dátum výjazdu |
| `PanelCleaning`: čistenie panelov s kontrolou | zásah | soiling | 540 € | do 14 dní |
| `TechnicianVisit`: výjazd technika (string, konektory) | zásah | string_outage, derating, inverter_fault | 205 € | do 14 dní |
| `VegetationTrimming`: orez vegetácie alebo úprava tienenia | zásah | shading | 310 € | do 14 dní |

Zákazník nikdy nelezie na strechu, kontroluje len zo zeme. Termíny sú kalendárne dni od vytvorenia odporúčania.

### Vzorec

```
q_c       = p_c / Σ p_porúch                             podiel príčiny c (pravdepodobnosti zo služby)
strata    = P × E × 14 × Σ_c (q_c × L_c)                 kWh, × V je strata v €
prínos(a) = P × E × V × Σ_c (q_c × L_c × D_c × e_a,c)    €
čistý(a)  = prínos(a) − náklad(a)                        €
```

- `P` = 0,14 pri riziku aspoň na prahu z modelu (`riskThreshold`). Pod prahom odporúčanie nevznikne.
- `E` = priemerná očakávaná denná výroba z uložených predikcií za posledných 14 dní (kWh).
- `V` = hodnota stratenej kWh, `L_c` = denná strata, `D_c` = počet dní straty, ktorým sa dá predísť.
- `e_a,c` = účinnosť opatrenia `a` pri príčine `c`. Pri overení je to šanca, že povedie k včasnej náprave. Cena následnej opravy sa nepočíta, prínos overenia je preto horný odhad.

### Rozhodovacia tabuľka

Pravidlá sa vyhodnotia v tomto poradí, platí prvé splnené:

| # | Podmienka | Výsledok |
|---|---|---|
| 1 | riziko je pod prahom | žiadne odporúčanie, riziko je len v prehľade |
| 2 | príčina je soiling a do 48 hodín má napršať aspoň 5 mm za deň | `Monitor`, dážď panely očistí (ADR #187) |
| 3 | aspoň jedno dostupné opatrenie má čistý prínos nad 0 € | opatrenie s najvyšším čistým prínosom |
| 4 | elektráreň má výjazd do 14 dní a náklad prehliadky je v limite overenia | `PreventiveInspection` |
| 5 | príčina je soiling alebo shading a náklad je v limite overenia | `CustomerCheck` |
| 6 | príčina je string_outage, derating alebo inverter_fault a náklad je v limite overenia | `RemoteDiagnostics` |
| 7 | inak | `Monitor` |

„Príčina“ je `likelyCause`. Dostupnosť opatrenia sa riadi ňou, vzorec však počíta so všetkými príčinami podľa `q_c`. **Limit overenia** je 15 €.

**Pri rovnosti** (rozdiel najviac 1 € od najvyššieho čistého prínosu) vyhrá nižší náklad, potom skorší termín, potom poradie v katalógu. Výsledok je tak vždy rovnaký.

**Priorita** podľa očakávanej straty za 14 dní: aspoň 50 kWh `High`, aspoň 10 kWh `Medium`, inak `Low`. Hranice sú rovnaké ako pri tiketoch z alarmov (#117). Priorita určuje poradie, nemení ekonomiku opatrenia.

**Čas:** rozhoduje o ňom predpoveď dažďa, existujúci výjazd a termín z katalógu. Vyťaženie technikov sa automaticky nepočíta: presný termín a technika vyberie plánovač v kalendári (#36). Automatické plánovanie by bolo nad rozsah zadania.

**Bez opakovania:** elektráreň má najviac jedno navrhnuté odporúčanie (`Proposed`), ďalšie denné hodnotenie ho aktualizuje. Po prijatí alebo zamietnutí sa pre tú istú príčinu 14 dní nové nevytvorí. Dni s alarmom podvýroby nemajú hodnotenie (#471), rieši ich tiket z alarmu. Prijatie odporúčania doplní otvorený tiket, inak založí nový (#473).

### Predvolené parametre

Všetky sú v konfigurácii (`Maintenance:Prescription`), v kóde nie sú natvrdo. Ceny sú s DPH.

| Parameter | Hodnota | Zdroj |
|---|---:|---|
| Podiel porúch pri upozornení `P` | 0,14 | experiment: 14,3 % a 14,1 % |
| Hodnota energie `V` | 0,13 €/kWh | výpočet nižšie, časť je predpoklad |
| Čistenie panelov a ich kontrola | 540 € | cenník [1] |
| Kontrola stringu a oprava DC alebo MC4 konektora na streche | 205 € | cenník [1] |
| Vzdialená diagnostika, preventívna prehliadka pri výjazde | 12,50 € | **predpoklad:** 15 minút zo sadzby 50 €/h [1] |
| Kontrola zákazníkom | 4,20 € | **predpoklad:** 5 minút operátora pri 50 €/h [1] |
| Úprava tienenia | 310 € | **predpoklad:** výjazd 210 € a 2 hodiny po 50 € [1] |
| Strata `L`: soiling / shading / string / derating / striedač | 5,82 / 4,33 / 18,21 / 2,56 / 8,12 % | experiment |
| Dni `D` v rovnakom poradí | 55 / 37 / 7,5 / 12 / 1 | stred rozsahov trvania z ADR #187 |
| Limit overenia | 15 € | prevádzkové rozhodnutie |
| Hranice priority | 10 a 50 kWh | `Ml:TicketMediumLostKwh`, `Ml:TicketHighLostKwh` (#117) |

Účinnosť `e` je **predpoklad**, zdroj pre ňu nemáme:

| Opatrenie | soiling | shading | string_outage | derating | inverter_fault |
|---|---:|---:|---:|---:|---:|
| `RemoteDiagnostics` | – | – | 0,3 | 0,3 | 0,5 |
| `CustomerCheck` | 0,2 | 0,4 | – | – | – |
| `PreventiveInspection` | 0,5 | 0,5 | 0,5 | 0,5 | 0,5 |
| `PanelCleaning` | 0,9 | – | – | – | – |
| `TechnicianVisit` | – | – | 0,9 | 0,5 | 0,5 |
| `VegetationTrimming` | – | 0,7 | – | – | – |

**Hodnota energie:**

1. Ušetrená kWh pri vlastnej spotrebe je dodávka DD2 0,1467 € s DPH [2] a variabilné zložky západného Slovenska [3]: prenos 3,0, systémové služby 11,0, polovica distribúcie 16,5 (pomer variabilnej a fixnej časti 50 : 50), straty 7,5, TPS 14,1 a NJF 3,3. Spolu 55,4 €/MWh, po pripočítaní 23 % DPH 0,068 €/kWh. Vlastná spotreba má teda hodnotu 0,215 €/kWh.
2. **Predpoklad:** polovica výroby sa spotrebuje a prebytok má hodnotu 0,05 €/kWh. Overenú výkupnú cenu pre domácnosti sme nenašli.
3. 0,5 × 0,215 + 0,5 × 0,05 = 0,132, zaokrúhlene 0,13 €/kWh.

Priemerná koncová cena 233,9 €/MWh [3] sa nepoužije. Sú v nej aj fixné platby, ktoré výroba neušetrí.

### Vyriešený príklad

Elektráreň 9,9 kWp, `E` = 45 kWh denne. Do 48 hodín nemá pršať a výjazd nie je naplánovaný. Pravdepodobnosti sú z ukážky endpointu v `ml/README.md`: soiling 0,7442, shading 0,0475, derating 0,0152, ostatné poruchy 0. Riziko modelu je 0,81 (prah 0,45) a príčina soiling.

1. **Podiely príčin:** súčet porúch je 0,8069, takže `q` = soiling 0,922, shading 0,059, derating 0,019.
2. **Očakávaná strata za 14 dní:** 0,14 × 45 × 14 × (0,922 × 0,0582 + 0,059 × 0,0433 + 0,019 × 0,0256) = **5,0 kWh**, teda 0,65 €. Priorita je `Low`.
3. **Čistenie:** 0,14 × 45 × 0,13 × (0,922 × 0,0582 × 55 × 0,9) = **2,18 €**, čistý prínos 2,18 − 540 = **−537,82 €**.
4. **Kontrola zákazníkom:** 0,14 × 45 × 0,13 × (0,922 × 0,0582 × 55 × 0,2 + 0,059 × 0,0433 × 37 × 0,4) = **0,51 €**, čistý prínos 0,51 − 4,20 = **−3,69 €**.
5. **Výber:** nič nemá kladný čistý prínos (pravidlo 3) a výjazd nie je naplánovaný (pravidlo 4). Pravidlo 5 vyberie **`CustomerCheck`**, lebo 4,20 € je pod limitom 15 €. Termín je do 5 dní.

S výjazdom do 14 dní by pravidlo 4 vybralo `PreventiveInspection` (prínos 1,25 €, čistý −11,25 €). Pri predpovedi aspoň 5 mm dažďa by pravidlo 2 vybralo `Monitor`.

### Šablóna zdôvodnenia

Text sa skladá z uložených čísel bez generatívneho modelu, rovnaké vstupy teda dajú rovnaký text. Čísla majú slovenský formát. Podľa použitého pravidla sa vyberie jedna veta `{dôvod}`.

```
Model vyhodnotil riziko {riziko} (prah {prah}), najpravdepodobnejšia príčina je {príčina}.
Pri takom upozornení porucha do 14 dní nastane približne v {P} % prípadov.
Očakávaná strata za 14 dní je {strata_kWh} kWh ({strata_€} €).
Odporúčame: {opatrenie}, termín {termín}. Náklad je {náklad} €, očakávaný prínos {prínos} €,
čistý prínos {čistý} €. Priorita: {priorita}. {dôvod}
```

| Pravidlo | `{dôvod}` |
|---|---|
| 2 | „V najbližších 48 hodinách má napršať aspoň 5 mm za deň, dážď môže panely očistiť.“ |
| 3 | „Toto opatrenie má spomedzi dostupných opatrení najvyšší čistý prínos po zohľadnení pravidla pri rovnosti.“ |
| 4 | „Samostatný zásah sa neoplatí, kontrola sa však dá spojiť s naplánovaným výjazdom.“ |
| 5 a 6 | „Samostatný zásah sa neoplatí. Odporúčame lacné overenie, aj keď jeho prínos z ušetrenej energie nepokryje náklad.“ |
| 7 | „Žiadne opatrenie sa neoplatí a overenie je nad povoleným limitom.“ |

Pri príčine string_outage alebo inverter_fault sa pridá veta: „Túto príčinu model pri testovaní neurčil správne ani raz, najprv ju treba overiť.“

Text pre príklad vyššie (odporúčanie vytvorené 1. 12. 2026):

> Model vyhodnotil riziko 0,81 (prah 0,45), najpravdepodobnejšia príčina je znečistenie panelov. Pri takom upozornení porucha do 14 dní nastane približne v 14 % prípadov. Očakávaná strata za 14 dní je 5,0 kWh (0,65 €). Odporúčame: kontrola panelov zákazníkom zo zeme, termín 6. 12. 2026. Náklad je 4,20 €, očakávaný prínos 0,51 €, čistý prínos −3,69 €. Priorita: nízka. Samostatný zásah sa neoplatí. Odporúčame lacné overenie, aj keď jeho prínos z ušetrenej energie nepokryje náklad.

## Dôsledky

- Pri predvolených cenách dostanú domáce elektrárne sledovanie alebo lacné overenie, nie drahý výjazd. **Čistenie, samostatný výjazd a úprava tienenia sa v deme nemusia objaviť.** Je to výsledok cien a úspešnosti modelu, nie chyba. Pravidlá overia unit testy s konfiguráciou, pri ktorej majú kladný prínos.
- Katalóg má 7 opatrení vrátane preventívnej prehliadky. Rozhodujú náklady, riziko a čas, priorita určuje poradie.
- Ukladajú sa všetky vstupy a výsledky výpočtu vrátane verzie modelu. Neskoršia zmena cien tak nezmení zdôvodnenie staršieho odporúčania.
- Odporúčanie vždy schvaľuje človek (#473). Výsledky overení sa neskôr dajú použiť na spresnenie `P` a účinností.
- Po zmene modelu alebo prahu treba experiment spustiť znova a aktualizovať `P` aj straty.

## Riziká a neoverené

- **14 % nie je garantovaná úspešnosť.** Váha 0,1 vychádza z predpokladanej frekvencie porúch (ADR #187). Reálne polia boli vybrané preto, že epizódy mali, a ich epizóda je iný cieľ (aspoň 7 dní s pomerom pod 0,85). Dni tej istej epizódy navyše nie sú nezávislé. Blízka zhoda čísel preto môže byť čiastočne náhodná.
- Meranie je z Alice Springs. Na Slovensku môže byť podiel aj strata iná, najmä pri znečistení kvôli častejšiemu dažďu.
- `L` pochádza zo syntetických porúch a pri string_outage závisí od počtu stringov (tu 2). `D` a frekvencia sú parametre simulácie, nie merania zo servisu.
- Vzorec nepočíta už existujúcu stratu. Pomer `r` zo systému zahŕňa aj chybu nekalibrovanej predikcie výroby (#378), ktorá by mohla vyzerať ako strata. Dá sa doplniť po kalibrácii.
- Cenník [1] je od konkurenčného dodávateľa, je pre koncového zákazníka a riešenia do 10 kW. Neuvádza, či cena kontroly stringu zahŕňa aj výjazd (210 €); ADR predpokladá, že áno. Ak nie, náklad je 415 € a výjazd sa oplatí ešte menej. **Interné náklady firmy nepoznáme.** Pred skutočným nasadením ich treba doplniť do konfigurácie.
- Hodnota energie závisí od sadzby, distribučnej oblasti, vlastnej spotreby a zmluvy na prebytky. Zložky v [3] berieme ako ceny bez DPH, lebo DPH je v dokumente samostatná položka. Podľa [2] má odberné miesto s výrobou distribučnú sadzbu D3, jej variabilná časť sa môže líšiť.
- Predpoveď dažďa má len 48 hodín a ukladá sa až od #471. Ak chýba, pravidlo 2 sa nepoužije.

## Zdroje

Dokumenty boli prečítané 30. 11. 2026.

1. Energetika Slovensko, a. s.: Cenník služieb dodávateľa – Fotovolt, účinný od 19. 11. 2026, ceny s 23 % DPH. https://www.zse.sk/dokumenty/cennik-sluzieb-dodavatela-zse-fotovolt.pdf
2. Energetika Slovensko, a. s.: Cenník za dodávku elektriny za cenu neregulovanú úradom pre domácnosti (produktový rad ZSE), účinný od 1. 1. 2026. Ceny nezahŕňajú distribúciu a ďalšie regulované položky. https://www.zse.sk/dokumenty/cennik-za-dodavku-elektriny-za-cenu-neregulovanu-uradom-pre-domacnosti.pdf
3. Západoslovenská distribučná: Ceny do vrecka – Domácnosti, ceny pre rok 2026. https://www.zsdis.sk/documents/96765/ZSD_Ceny-do-vrecka.pdf

Údaje z experimentu pochádzajú z DKASC, citácia a vyhlásenie sú v [ADR #461](spike-461-dataset-predikcia-poruch.md#licencia-a-citácia-dkasc).

## Nadväzujúce issues

- #472: entita `MaintenanceRecommendation`, konfigurácia a výpočet podľa tohto ADR. Unit testy pre každé pravidlo a opatrenie, rovnosť, hranice a vyriešený príklad.
- #473: schválenie, zamietnutie a 14-dňová pauza pre rovnakú príčinu.
- #476: karta odporúčania musí viditeľne ukázať aj záporný čistý prínos.
- #479: dokumentácia prevezme príklad, zistenia o kalibrácii a obmedzenia.
