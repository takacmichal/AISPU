# Azure infraštruktúra (Bicep)

Celé prostredie SolarOps v Azure je opísané v [`main.bicep`](main.bicep) (#157). Rozhodnutia sú v ADR #211, #213, #215 a #277; ADR #277 mení región a hosting frontendu.

## Čo sa vytvorí

Všetko je v resource group `solarops-rg` v regióne **Poland Central** (predplatné Azure for Students povoľuje len niekoľko regiónov). Výnimkou je databáza v **Italy North**: Burstable PostgreSQL vracia študentskému predplatnému v Poland Central aj Sweden Central chybu `SkuNotAvailable` (región nastavuje `postgresLocation` v `main.bicepparam`).

| Zdroj | Názov | Poznámka |
|---|---|---|
| Container Apps prostredie | `solarops-env` | Consumption, logy do Log Analytics |
| API | `solarops-api` | verejné, port 8080, 0 až 1 replika |
| ML služba | `solarops-ml` | len interná, API ju volá na `http://solarops-ml` |
| Frontend | `solarops-web` | nginx, verejný, port 8080 |
| Job `solarops-migrate` | ručne | EF migrácie (`--job migrate`), spúšťa ho `deploy.sh` |
| Job `solarops-ml-analysis` | každú hodinu (`5 * * * *`, UTC) | analýza inštalácií, alarmy a tikety |
| Job `solarops-maintenance-risk` | denne o 4:30 UTC | riziko porúch za predošlý deň (#471) |
| Job `solarops-weather` | denne o 3:30 UTC | predpoveď počasia |
| PostgreSQL Flexible Server | `solarops-db-<región>-<suffix>` | 16, B1ms, 32 GB, zálohy 7 dní, Italy North |
| Key Vault | `solarops-kv-<suffix>` | tajomstvá, prístup cez RBAC |
| Storage Account | `solaropsst<suffix>` | súkromný kontajner `models` s ML modelmi, bez kľúčov, prístup len cez RBAC ([`models.bicep`](models.bicep), #469) |
| Managed identity | `solarops-identity` | aplikácie a joby ňou čítajú tajomstvá z Key Vault, ML služba modely z Blob Storage |
| Managed identity | `solarops-deploy` | CD pipeline sa ňou prihlasuje cez OIDC, Contributor len na `solarops-rg` |
| Log Analytics | `solarops-logs` | 30 dní, limit 1 GB denne |
| Upozornenia | `solarops-alerts`, `solarops-api-5xx`, `solarops-api-restarts`, `solarops-ml-restarts` | e-mail na `SOLAROPS_ALERT_EMAIL` (#168) |

Joby používajú obraz API. Plán ML analýzy, rizika porúch a počasia je v API vypnutý (`Ml__AnalysisEnabled=false`, `Maintenance__Enabled=false`, `Weather__Enabled=false`), robia ho joby. Job `solarops-maintenance-risk` vytvorí `deploy.sh`; CD (`deploy.yml`) jeho obraz zatiaľ neaktualizuje, nový obraz dostane pri ďalšom `deploy.sh`.

## Tajomstvá

V gite nie je žiadne tajomstvo. `deploy.sh` pri prvom behu vygeneruje do `infra/.env` (ignorovaný, práva 600):

- `SOLAROPS_POSTGRES_PASSWORD` – heslo správcu PostgreSQL,
- `SOLAROPS_JWT_SIGNING_KEY` – podpisový kľúč JWT,
- `SOLAROPS_ADMIN_PASSWORD` – heslo prvého admina `admin@solarops.local`.

Bicep ich zapíše do Key Vault (`postgres-connection`, `jwt-signing-key`, `admin-password`). Container Apps ich čítajú cez managed identity ako referencie na Key Vault, nie ako hodnoty. `infra/.env` si odlož; bez neho ďalší beh vygeneruje nové heslá a zmení ich v Azure.

Kľúč AI asistenta `SOLAROPS_GEMINI_API_KEY` je voliteľný a skript ho **negeneruje**. Kľúč z Google AI Studio vlož do `infra/.env` a spusti `deploy.sh`. Bicep ho uloží do Key Vault ako `gemini-api-key` a API ho dostane ako `Gemini__ApiKey` (referencia na Key Vault). Bez kľúča sa tajomstvo ani premenná nevytvoria a asistent vracia 503. Ak kľúč z `infra/.env` neskôr odstrániš, ďalší `deploy.sh` odoberie premennú z API, starý secret však v Key Vault ostane. Kľúč zmeníš tak, že v `infra/.env` prepíšeš hodnotu a znova spustíš `deploy.sh`. CD (`deploy.yml`) mení len obrazy, kľúč nechá tak.

Vypnutie alebo rotácia kľúča (napr. pri úniku):

1. V Google AI Studio (API keys) kľúč zruš. Tým prestane platiť okamžite, aj keď ho ešte drží API.
2. Rotácia: vytvor nový kľúč, zapíš ho do `SOLAROPS_GEMINI_API_KEY` v `infra/.env` a spusti `deploy.sh`. Bicep uloží novú verziu `gemini-api-key` a nová revízia API ju načíta.
3. Vypnutie: vymaž hodnotu z `infra/.env` a spusti `deploy.sh`, ktorý odoberie premennú z API. Potom zmaž aj secret: `az keyvault secret delete --vault-name <solarops-kv-…> --name gemini-api-key` (Key Vault ho drží v soft-delete, natrvalo `az keyvault secret purge`, ak to dovoľuje purge protection). Bez kľúča asistent vracia 503.

## Nasadenie

Predpoklady: `az login` do predplatného Azure for Students, zaregistrovaní provideri `Microsoft.App`, `Microsoft.DBforPostgreSQL`, `Microsoft.KeyVault` a `Microsoft.Storage`, obrazy API a ML v registri (zo CD #161 a #162, napr. `ghcr.io/takacmichal/aispu-api:<tag>`).

```bash
SOLAROPS_API_IMAGE=ghcr.io/takacmichal/aispu-api:<tag> \
SOLAROPS_ML_IMAGE=ghcr.io/takacmichal/aispu-ml:<tag> \
infra/deploy.sh
```

Skript:

1. vytvorí resource group a nasadí `main.bicep` s parametrami z `main.bicepparam`,
2. spustí job `solarops-migrate` a počká na jeho koniec,
3. reštartuje API, aby na novej schéme vytvorilo roly a prvého admina,
4. vypíše adresy frontendu a API a premenné pre CD pipeline.

Ďalšie behy môžu obrazy vynechať, ostanú nasadené. Frontend pri prvom nasadení beží ako prázdny nginx (`nginx-unprivileged`), lebo jeho build potrebuje adresu API (`VITE_API_URL`), ktorá vznikne až s prostredím. Skutočný obraz frontendu nasadí CD.

## CD pipeline

Workflow [`deploy.yml`](../.github/workflows/deploy.yml) (#161, #162) beží po každom pushi do `main`, ktorý mení `src/`, `ml/` alebo `frontend/`, a ručne cez *Run workflow*.

1. Postaví obrazy zmenených častí a nahrá ich do GHCR ako `ghcr.io/takacmichal/aispu-{api,ml}:<commit>` a `:latest`. Toto ide aj bez Azure, obrazy sú potom pripravené na prvý `deploy.sh`.
2. Ak sú nastavené premenné repozitára `AZURE_CLIENT_ID`, `AZURE_TENANT_ID` a `AZURE_SUBSCRIPTION_ID`, prihlási sa do Azure cez OIDC (identita `solarops-deploy`, len z prostredia `production`, žiadne heslo v GitHube) a nasadí:
   - pri zmene API: job `solarops-migrate` s novým obrazom a čaká na úspech, potom API a joby `solarops-ml-analysis` a `solarops-weather`,
   - pri zmene ML: službu `solarops-ml`,
   - pri zmene frontendu: postaví `aispu-web` s adresou API z Azure a nasadí `solarops-web`,
   - nakoniec zavolá `/health` API.

Neúspešná migrácia zastaví workflow skôr, než sa nasadí nové API. Container Apps v režime jednej revízie nechá prevádzku na starej revízii, kým nová neprejde readiness probe.

Prvé nasadenie:

1. Merge do `main` (alebo *Run workflow*) postaví obrazy API a ML.
2. Vlastník repozitára prepne balíčky `aispu-api`, `aispu-ml` a `aispu-web` na GHCR na **public** (repozitár je verejný, inak treba `SOLAROPS_REGISTRY_*`).
3. `infra/deploy.sh` s obrazmi `:latest` alebo `:<commit>`.
4. Vlastník repozitára nastaví tri premenné, ktoré vypísal `deploy.sh` (Settings → Secrets and variables → Actions → Variables). Nie sú tajné, prihlásenie funguje len z tohto repozitára.
5. *Run workflow* na `deploy` nasadí všetko vrátane frontendu.

Súkromné obrazy: nastav `SOLAROPS_REGISTRY_USERNAME` a `SOLAROPS_REGISTRY_PASSWORD` (napr. GHCR token s `read:packages`).

Overenie šablóny bez vytvárania zdrojov:

```bash
az bicep build --file infra/main.bicep
az deployment group validate -g <existujúca resource group> --parameters infra/main.bicepparam   # premenné SOLAROPS_* nastavené
```

## ML modely v Blob Storage (#469)

Obraz ML služby model neobsahuje (ADR #201). Služba si pri štarte stiahne `models/maintenance-risk/<verzia>/`; verziu určuje `maintenanceModelVersion` v `main.bicepparam`. Verzie sa neprepisujú (ADR #198).

Samotné úložisko sa dá nasadiť bez zásahu do aplikácií, jobov a databázy (treba už existujúcu identitu `solarops-identity`):

```bash
az provider register -n Microsoft.Storage --wait
az deployment group create -g solarops-rg -n solarops-models -f infra/models.bicep -p location=polandcentral
ACCOUNT=$(az deployment group show -g solarops-rg -n solarops-models --query properties.outputs.storageAccountName.value -o tsv)
```

Nahratie modelu. Kľúče sú vypnuté, preto používateľ raz potrebuje rolu *Storage Blob Data Contributor* na kontajneri (prejaví sa do niekoľkých minút):

```bash
az role assignment create --role "Storage Blob Data Contributor" \
  --assignee-object-id "$(az ad signed-in-user show --query id -o tsv)" --assignee-principal-type User \
  --scope "$(az storage account show -g solarops-rg -n "$ACCOUNT" --query id -o tsv)/blobServices/default/containers/models"

VERSION=20261130-random_forest-ee0e0640   # v metadata.json musí byť "git_dirty": false
az storage blob upload-batch --account-name "$ACCOUNT" --auth-mode login --overwrite false \
  -d models --destination-path "maintenance-risk/$VERSION" -s "ml/data/models/maintenance/$VERSION"
```

**Prvé nasadenie:** identitu a premenné ML služby nastaví až `infra/deploy.sh`, CD mení len obraz. Spusti ho po nahratí modelu a po zostavení obrazu s #469 (`SOLAROPS_ML_IMAGE`). **Nová verzia alebo rollback:** zmeň `maintenanceModelVersion` a spusti `deploy.sh`, alebo rýchlo:

```bash
az containerapp update -g solarops-rg -n solarops-ml --set-env-vars SOLAROPS_MAINTENANCE_MODEL_VERSION=<verzia>
```

Hodnotu potom zapíš aj do `main.bicepparam`, inak ju ďalší `deploy.sh` vráti. Ak sa model nenačíta, `POST /v1/maintenance/risk` vracia 503, príčina je v logu `solarops-ml` a predikcia výroby beží ďalej. Cena úložiska je podľa ADR #201 rádovo 0,02 EUR za GB mesačne (jedna verzia má ~50 MB).

## Prevádzka

```bash
# pred obhajobou bez studeného štartu (~cena: API a frontend bežia stále)
az containerapp update -g solarops-rg -n solarops-api --min-replicas 1
az containerapp update -g solarops-rg -n solarops-web --min-replicas 1

# logy aplikácie a jobu
az containerapp logs show -g solarops-rg -n solarops-api --tail 100
az containerapp job execution list -g solarops-rg -n solarops-migrate -o table

# ručné spustenie analýzy
az containerapp job start -g solarops-rg -n solarops-ml-analysis

# PostgreSQL mimo hodnotenia zastaviť (platí sa len úložisko)
az postgres flexible-server stop -g solarops-rg -n <solarops-db-...>

# po obhajobe všetko zmazať
az group delete -n solarops-rg
```

Náklady sú v ADR #277 (približne 15 až 20 USD za 5 dní v horšom prípade). Rozpočet `solarops-budget` (30 USD) posiela upozornenia vlastníkovi predplatného.

## Upozornenia (#168)

E-mail ide na adresu `SOLAROPS_ALERT_EMAIL` z `infra/.env`; `deploy.sh` ju pri prvom behu nastaví na prihlásený Azure účet. Prázdna hodnota upozornenia nevytvorí.

| Upozornenie | Kedy | Závažnosť |
|---|---|---|
| `solarops-api-5xx` | API vráti viac ako 5 odpovedí 5xx za 5 minút | 2 (varovanie) |
| `solarops-api-restarts`, `solarops-ml-restarts` | aplikácia sa reštartuje viac ako 2-krát za 15 minút (pád, neprejde štart) | 1 (chyba) |

Health endpointy: API `/health` (vrátane spojenia s databázou), ML `/health`. Obe používa readiness probe; liveness probe zámerne nie je, lebo výpadok databázy by inak reštartoval API.

Overenie, že e-mail príde (Azure pošle testovaciu správu):

```bash
az monitor action-group test-notifications create -g solarops-rg --action-group solarops-alerts \
  --alert-type metricstaticthreshold --add-action email owner <adresa>
```

## Známe obmedzenia

- **Režim prostredia:** Azure nové prostredie bez určeného režimu vytvorí ako *Express*, ktoré nemá joby, Key Vault referencie, interné mená služieb ani HTTP medzi aplikáciami. Šablóna preto nastavuje `environmentMode: 'WorkloadProfiles'` s profilom Consumption (platí sa za použitie, scale to zero ostáva).
- **Databáza v inom regióne** (Italy North) pridáva ku každému dotazu z Poland Central rádovo 20 ms.
- **Firewall databázy** povoľuje služby Azure (pravidlo `0.0.0.0`), nie len naše prostredie. Container Apps (Consumption) nemajú pevnú odchádzajúcu IP; uzavretie by vyžadovalo VNet.
- **Prvé nasadenie** môže zlyhať, ak sa priradenie roly pre Key Vault ešte nerozšírilo (aplikácia nevie načítať tajomstvo). Stačí `deploy.sh` spustiť znova.
- **Rate limiting za proxy:** API dôveruje `X-Forwarded-For` len od proxy Container Apps (`ForwardedHeaders__KnownNetworks__0=100.100.0.0/17`, rezervovaný rozsah infraštruktúry prostredia). Ak by Azure rozsah zmenil, všetci klienti by opäť zdieľali jeden limit prihlásení; adresu proxy ukáže `cat /proc/net/tcp6` v `az containerapp exec`.
- **ML model predikcie výroby:** nie je nahratý, služba počíta nekalibrovaným fyzikálnym modelom (#378). Z Blob Storage sa načítava len model rizika porúch (#469).
- Application Insights ešte nie je (#167).
