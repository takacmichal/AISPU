# Prezentácia projektu SolarOps (#190)

Súbor: `solarops-prezentacia.pptx` (14 snímok, max. 15). Poznámky rečníka sú v samotnom .pptx (Zobraziť > Poznámky). Stav k 2026-11-08.

## Snímky
1. Titulná
2. Čo je SolarOps (92 činností v BPMN, 6 rolí, 1 762 automatických testov)
3. Tím a rozdelenie práce (Člen A až D)
4. Roly v aplikácii a BPMN dráhy
5. BPMN: rozsah modelu (požiadavky zadania a podprocesy)
6. BPMN: celý proces (L1)
7. BPMN #68: automatický servis z detekcie
8. Architektúra a nasadenie v Azure
9. Technológie
10. Dáta a bezpečnosť
11. ML: predikcia výroby
12. ML: výsledky experimentu (graf nMAE z ADR #191)
13. ML: detekcia podvýroby (vyhodnotenie #118, ADR #194)
14. Stav a ďalšie kroky

## Doplniť pred prezentáciou
- Mená členov tímu na snímke 3 (zdroje ich neuvádzajú, použité „Člen A až D“ zo Sprintu 0).
- Pred obhajobou overiť čísla na snímke 2, ak pribudnú testy (počty sú k 2026-11-08).

## Zdroje
`docs/bpmn` (PNG L1 a #68, počty z `solarops-bpmn.drawio`), `infra/main.bicep`, ADR #185, #191, #193, #194, #207, #213, #218, `ml/reports/detection-eval.md`, README.md.

## Zadanie 2 (#480)

Súbor: `solarops-zadanie-2.pptx` (8 snímok v rovnakom štýle, poznámky rečníka sú v .pptx, grafy sa dajú upraviť v PowerPointe). Stav k 2026-11-30. Samostatný súbor nezvyšuje počet snímok prvej prezentácie (14, max. 15).

1. Titulná
2. Od rizika k servisnému tiketu (prediktívna a preskriptívna časť)
3. Dáta: reálna výroba, vložené poruchy
4. Dva algoritmy, vyhral Random Forest
5. Čo model rozpozná a čo nie
6. Ako systém vyberá opatrenie (príklad z ADR #462)
7. Demo: od tienenia po tiket
8. Zhrnutie a obmedzenia

**Pred prezentáciou:** porovnať hodnoty na snímke 7 s výsledkom posledného resetu, závisia od počasia. Mená členov tímu v nej nie sú, v prípade potreby ich treba doplniť. Postup dema je v [scenar.md](../demo/scenar.md).

**Zdroje:** ADR #461, #462 a #187, `ml/reports/maintenance-model-comparison.md`, `ml/reports/demo-480-plants.json`, `docs/zadanie-2/img` (údaje DKA Solar Centre, zdroj je uvedený v obrázku).
