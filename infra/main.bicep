// Azure environment of SolarOps (#157; ADR #211, #213, #215 and #277).
// Deploy with infra/deploy.sh; parameters come from main.bicepparam, secrets from environment variables, never from git.
targetScope = 'resourceGroup'

@description('Azure region. The Azure for Students subscription allows only a few regions (ADR #277).')
param location string = resourceGroup().location

@description('Prefix of all resource names.')
@minLength(3)
@maxLength(12)
param prefix string = 'solarops'

@description('API image. The jobs run the same image with `--job <name>`.')
param apiImage string

@description('ML service image.')
param mlImage string

@description('Version of the fault risk model in Blob Storage (models/maintenance-risk/<version>, #469).')
param maintenanceModelVersion string

@description('Frontend image. Until the first frontend build any nginx serving on port 8080 works as a placeholder.')
param webImage string

@description('Minimum replicas of the API and the frontend: 0 scales to zero, 1 avoids cold starts (before the defence).')
@minValue(0)
@maxValue(1)
param minReplicas int = 0

@secure()
@description('Password of the PostgreSQL administrator. Must not contain ";" because it is part of the connection string.')
param postgresAdminPassword string

@description('Region of PostgreSQL. Azure for Students gets SkuNotAvailable for Burstable servers in some regions (main.bicepparam).')
param postgresLocation string = location

@secure()
@description('JWT signing key, at least 32 bytes.')
param jwtSigningKey string

@secure()
@description('Password of the first administrator admin@solarops.local (ADR #277).')
param adminPassword string

@description('GitHub repository (owner/name) whose CD pipeline may sign in to Azure through OIDC (#161).')
param githubRepository string = 'takacmichal/AISPU'

@description('The same repository with the owner and repository IDs, as GitHub puts it in the OIDC subject (gh api repos/<owner>/<name>).')
param githubRepositoryWithIds string = 'takacmichal@57014903/AISPU@1394459104'

@description('E-mail for the alerts (#168). Empty: no alerts are created.')
param alertEmail string = ''

@description('Container registry of the images.')
param registryServer string = 'ghcr.io'

@description('Registry user; empty for public images.')
param registryUsername string = ''

@secure()
@description('Registry password or token; empty for public images.')
param registryPassword string = ''

@secure()
@description('Gemini API key of the AI assistant. Empty: no Key Vault secret, the assistant answers 503.')
param geminiApiKey string = ''

var suffix = take(uniqueString(resourceGroup().id), 8)
var postgresLogin = 'solarops'
var databaseName = 'solarops'
var names = {
  logs: '${prefix}-logs'
  identity: '${prefix}-identity'
  deployIdentity: '${prefix}-deploy'
  keyVault: '${prefix}-kv-${suffix}'
  postgres: '${prefix}-db-${postgresLocation}-${suffix}'
  environment: '${prefix}-env'
  api: '${prefix}-api'
  ml: '${prefix}-ml'
  web: '${prefix}-web'
  migrateJob: '${prefix}-migrate'
  mlJob: '${prefix}-ml-analysis'
  riskJob: '${prefix}-maintenance-risk'
  weatherJob: '${prefix}-weather'
}

// ---------------------------------------------------------------- logs, identity, secrets

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: names.logs
  location: location
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
    // Cost cap: ingestion stops for the day after 1 GB.
    workspaceCapping: { dailyQuotaGb: 1 }
  }
}

// Identity of the container apps and jobs, used to read the Key Vault secrets and the ML models.
resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: names.identity
  location: location
}

resource keyVault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: names.keyVault
  location: location
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
  }
}

var keyVaultSecretsUserRole = '4633458b-17de-408a-b874-0445c86b69e6'

resource secretsReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(keyVault.id, identity.id, keyVaultSecretsUserRole)
  scope: keyVault
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', keyVaultSecretsUserRole)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// ---------------------------------------------------------------- ML models

module models 'models.bicep' = {
  name: '${prefix}-models'
  params: { location: location, prefix: prefix }
  dependsOn: [identity] // the module looks it up by name
}

// ---------------------------------------------------------------- CD pipeline (#161, #162)

// GitHub Actions signs in as this identity through OIDC, so no Azure password is stored in GitHub.
// Only jobs of the `production` environment of the repository get a token for it.
resource deployIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: names.deployIdentity
  location: location
}

resource githubCredential 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = {
  parent: deployIdentity
  name: 'github-production'
  properties: {
    issuer: 'https://token.actions.githubusercontent.com'
    subject: 'repo:${githubRepository}:environment:production'
    audiences: ['api://AzureADTokenExchange']
  }
}

// GitHub now sends the owner and repository IDs in the subject (repo:owner@id/name@id:...).
// Credentials of one identity cannot be written in parallel, hence dependsOn.
resource githubCredentialWithIds 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = {
  parent: deployIdentity
  name: 'github-production-ids'
  properties: {
    issuer: 'https://token.actions.githubusercontent.com'
    subject: 'repo:${githubRepositoryWithIds}:environment:production'
    audiences: ['api://AzureADTokenExchange']
  }
  dependsOn: [githubCredential]
}

// Contributor on this resource group only: update images and start the migration job.
var contributorRole = 'b24988ac-6180-42a0-ab88-20f7382dd24c'

resource deployContributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(resourceGroup().id, deployIdentity.id, contributorRole)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', contributorRole)
    principalId: deployIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// ---------------------------------------------------------------- database (ADR #213)

resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: names.postgres
  location: postgresLocation
  sku: { name: 'Standard_B1ms', tier: 'Burstable' }
  properties: {
    version: '16'
    administratorLogin: postgresLogin
    administratorLoginPassword: postgresAdminPassword
    storage: { storageSizeGB: 32, autoGrow: 'Disabled' }
    backup: { backupRetentionDays: 7, geoRedundantBackup: 'Disabled' }
    highAvailability: { mode: 'Disabled' }
    network: { publicNetworkAccess: 'Enabled' }
    authConfig: { activeDirectoryAuth: 'Disabled', passwordAuth: 'Enabled' }
  }
}

resource database 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: postgres
  name: databaseName
  properties: { charset: 'UTF8', collation: 'en_US.utf8' }
}

// Container Apps (Consumption) have no fixed outbound IP. The 0.0.0.0 rule admits connections from Azure services only;
// closing the server to one environment would need a VNet (ADR #277, risks).
resource allowAzureServices 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2024-08-01' = {
  parent: postgres
  name: 'AllowAzureServices'
  properties: { startIpAddress: '0.0.0.0', endIpAddress: '0.0.0.0' }
  // The server accepts one change at a time.
  dependsOn: [database]
}

resource connectionSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'postgres-connection'
  properties: {
    value: 'Host=${postgres.properties.fullyQualifiedDomainName};Port=5432;Database=${databaseName};Username=${postgresLogin};Password=${postgresAdminPassword};SslMode=Require'
  }
}

resource jwtSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'jwt-signing-key'
  properties: { value: jwtSigningKey }
}

resource adminSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'admin-password'
  properties: { value: adminPassword }
}

// Optional: created only when SOLAROPS_GEMINI_API_KEY is set (infra/.env).
var usesGemini = !empty(geminiApiKey)

resource geminiSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (usesGemini) {
  parent: keyVault
  name: 'gemini-api-key'
  properties: { value: geminiApiKey }
}

// ---------------------------------------------------------------- container apps (ADR #211, #277)

// Without an explicit mode Azure creates an Express environment, which has no jobs, Key Vault references,
// internal service names or insecure ingress. The Consumption profile keeps pay-per-use and scale to zero.
resource environment 'Microsoft.App/managedEnvironments@2026-07-01' = {
  name: names.environment
  location: location
  properties: {
    environmentMode: 'WorkloadProfiles'
    workloadProfiles: [{ name: 'Consumption', workloadProfileType: 'Consumption' }]
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logs.properties.customerId
        sharedKey: logs.listKeys().primarySharedKey
      }
    }
  }
}

var apiFqdn = '${names.api}.${environment.properties.defaultDomain}'
var webFqdn = '${names.web}.${environment.properties.defaultDomain}'
var userIdentity = { type: 'UserAssigned', userAssignedIdentities: { '${identity.id}': {} } }

var usesRegistryLogin = !empty(registryUsername)
var registries = usesRegistryLogin ? [{ server: registryServer, username: registryUsername, passwordSecretRef: 'registry-password' }] : []
var registrySecrets = usesRegistryLogin ? [{ name: 'registry-password', value: registryPassword }] : []

// Container Apps read the newest version of these Key Vault secrets when a revision or job execution starts.
var connectionSecretRef = { name: 'postgres-connection', keyVaultUrl: connectionSecret.properties.secretUri, identity: identity.id }
var backendSecrets = concat([connectionSecretRef], registrySecrets)
var geminiSecrets = usesGemini ? [{ name: 'gemini-api-key', keyVaultUrl: geminiSecret!.properties.secretUri, identity: identity.id }] : []
var geminiEnv = usesGemini ? [{ name: 'Gemini__ApiKey', secretRef: 'gemini-api-key' }] : []
var apiSecrets = concat([
  connectionSecretRef
  { name: 'jwt-signing-key', keyVaultUrl: jwtSecret.properties.secretUri, identity: identity.id }
  { name: 'admin-password', keyVaultUrl: adminSecret.properties.secretUri, identity: identity.id }
], geminiSecrets, registrySecrets)

// Shared by the API and the jobs that run its image.
var backendEnv = [
  { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
  { name: 'ConnectionStrings__Postgres', secretRef: 'postgres-connection' }
  { name: 'Ml__BaseUrl', value: 'http://${names.ml}' }
  // The ML service scales to zero and needs time to start.
  { name: 'Ml__TimeoutSeconds', value: '60' }
  // The schedules run as the ml-analysis, maintenance-risk and weather jobs, not inside the API (ADR #277).
  { name: 'Ml__AnalysisEnabled', value: 'false' }
  { name: 'Maintenance__Enabled', value: 'false' }
  { name: 'Weather__Enabled', value: 'false' }
]
var backendResources = { cpu: json('0.5'), memory: '1Gi' }

resource api 'Microsoft.App/containerApps@2024-03-01' = {
  name: names.api
  location: location
  identity: userIdentity
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: { external: true, targetPort: 8080, transport: 'auto' }
      secrets: apiSecrets
      registries: registries
    }
    template: {
      containers: [
        {
          name: 'api'
          image: apiImage
          resources: backendResources
          env: concat(backendEnv, [
            // No distributor is connected, the demo answers for it (docs/simulator-distribucky.md, Admin and Operator only).
            { name: 'ConnectionRequest__Simulator__Enabled', value: 'true' }
            { name: 'Jwt__SigningKey', secretRef: 'jwt-signing-key' }
            { name: 'Admin__Password', secretRef: 'admin-password' }
            { name: 'Cors__AllowedOrigins__0', value: 'https://${webFqdn}' }
            // The Container Apps ingress proxy connects from the reserved infrastructure range (seen: 100.100.0.80
            // and .113). Trusting it lets the login rate limit (#379) count each client IP, not one shared proxy IP.
            { name: 'ForwardedHeaders__KnownNetworks__0', value: '100.100.0.0/17' }
          ], geminiEnv)
          probes: [
            { type: 'Readiness', httpGet: { path: '/health', port: 8080 }, initialDelaySeconds: 5, periodSeconds: 10 }
          ]
        }
      ]
      // One replica: the rate limiter and the startup seeding are per process.
      scale: { minReplicas: minReplicas, maxReplicas: 1 }
    }
  }
  dependsOn: [secretsReader]
}

// Internal ingress: only apps in the environment (the API and the jobs) reach it, as http://<name> (ADR #196).
resource ml 'Microsoft.App/containerApps@2024-03-01' = {
  name: names.ml
  location: location
  identity: userIdentity
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: { external: false, targetPort: 8000, transport: 'auto', allowInsecure: true }
      secrets: registrySecrets
      registries: registries
    }
    template: {
      containers: [
        {
          name: 'ml'
          image: mlImage
          resources: backendResources
          env: [
            // The image has no model, the service downloads it at startup (ADR #201).
            { name: 'SOLAROPS_MODEL_STORE_URL', value: models.outputs.containerUrl }
            { name: 'SOLAROPS_MAINTENANCE_MODEL_VERSION', value: maintenanceModelVersion }
            { name: 'AZURE_CLIENT_ID', value: identity.properties.clientId }
          ]
          probes: [
            { type: 'Readiness', httpGet: { path: '/health', port: 8000 }, initialDelaySeconds: 5, periodSeconds: 10 }
          ]
        }
      ]
      scale: { minReplicas: 0, maxReplicas: 1 }
    }
  }
}

resource web 'Microsoft.App/containerApps@2024-03-01' = {
  name: names.web
  location: location
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: { external: true, targetPort: 8080, transport: 'auto' }
      secrets: registrySecrets
      registries: registries
    }
    template: {
      containers: [
        {
          name: 'web'
          image: webImage
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          // Exact API origin for the CSP connect-src (frontend/nginx/default.conf.template).
          env: [{ name: 'API_ORIGIN', value: 'https://${apiFqdn}' }]
          // "/" and not "/healthz", so the placeholder image passes as well.
          probes: [
            { type: 'Readiness', httpGet: { path: '/', port: 8080 }, initialDelaySeconds: 2, periodSeconds: 10 }
          ]
        }
      ]
      scale: { minReplicas: minReplicas, maxReplicas: 1 }
    }
  }
}

// ---------------------------------------------------------------- jobs (ADR #277)

// Started by the deployment before a new API revision; the API migrates by itself only in Development.
resource migrateJob 'Microsoft.App/jobs@2024-03-01' = {
  name: names.migrateJob
  location: location
  identity: userIdentity
  properties: {
    environmentId: environment.id
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 600
      replicaRetryLimit: 0
      manualTriggerConfig: { parallelism: 1, replicaCompletionCount: 1 }
      secrets: backendSecrets
      registries: registries
    }
    template: {
      containers: [
        { name: 'migrate', image: apiImage, args: ['--job', 'migrate'], env: backendEnv, resources: backendResources }
      ]
    }
  }
  dependsOn: [secretsReader]
}

// Hourly analysis of the monitored installations (alarms and tickets, #33).
resource mlJob 'Microsoft.App/jobs@2024-03-01' = {
  name: names.mlJob
  location: location
  identity: userIdentity
  properties: {
    environmentId: environment.id
    configuration: {
      triggerType: 'Schedule'
      replicaTimeout: 900
      replicaRetryLimit: 0
      scheduleTriggerConfig: { cronExpression: '5 * * * *', parallelism: 1, replicaCompletionCount: 1 }
      secrets: backendSecrets
      registries: registries
    }
    template: {
      containers: [
        { name: 'ml-analysis', image: apiImage, args: ['--job', 'ml-analysis'], env: backendEnv, resources: backendResources }
      ]
    }
  }
  dependsOn: [secretsReader]
}

// Daily fault risk of the previous local day (#471). A retry only evaluates the same day again.
resource riskJob 'Microsoft.App/jobs@2024-03-01' = {
  name: names.riskJob
  location: location
  identity: userIdentity
  properties: {
    environmentId: environment.id
    configuration: {
      triggerType: 'Schedule'
      replicaTimeout: 900
      replicaRetryLimit: 1
      scheduleTriggerConfig: { cronExpression: '30 4 * * *', parallelism: 1, replicaCompletionCount: 1 }
      secrets: backendSecrets
      registries: registries
    }
    template: {
      containers: [
        { name: 'maintenance-risk', image: apiImage, args: ['--job', 'maintenance-risk'], env: backendEnv, resources: backendResources }
      ]
    }
  }
  dependsOn: [secretsReader]
}

// Daily 48-hour weather forecast (#104), before the morning production.
resource weatherJob 'Microsoft.App/jobs@2024-03-01' = {
  name: names.weatherJob
  location: location
  identity: userIdentity
  properties: {
    environmentId: environment.id
    configuration: {
      triggerType: 'Schedule'
      replicaTimeout: 600
      replicaRetryLimit: 1
      scheduleTriggerConfig: { cronExpression: '30 3 * * *', parallelism: 1, replicaCompletionCount: 1 }
      secrets: backendSecrets
      registries: registries
    }
    template: {
      containers: [
        { name: 'weather-refresh', image: apiImage, args: ['--job', 'weather-refresh'], env: backendEnv, resources: backendResources }
      ]
    }
  }
  dependsOn: [secretsReader]
}

// ---------------------------------------------------------------- alerts (#168)

resource alertGroup 'Microsoft.Insights/actionGroups@2023-01-01' = if (!empty(alertEmail)) {
  name: '${prefix}-alerts'
  location: 'global'
  properties: {
    groupShortName: 'SolarOps'
    enabled: true
    emailReceivers: [{ name: 'owner', emailAddress: alertEmail, useCommonAlertSchema: true }]
  }
}

// Server errors of the API. A few are tolerated, e.g. the ML service waking up from zero.
resource apiErrorsAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = if (!empty(alertEmail)) {
  name: '${prefix}-api-5xx'
  location: 'global'
  properties: {
    description: 'The API returned more than 5 server errors (5xx) in 5 minutes.'
    severity: 2
    enabled: true
    scopes: [api.id]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT5M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          criterionType: 'StaticThresholdCriterion'
          name: 'server-errors'
          metricNamespace: 'Microsoft.App/containerApps'
          metricName: 'Requests'
          dimensions: [{ name: 'statusCodeCategory', operator: 'Include', values: ['5xx'] }]
          operator: 'GreaterThan'
          threshold: 5
          timeAggregation: 'Total'
        }
      ]
    }
    actions: [{ actionGroupId: alertGroup.id }]
  }
}

// Repeated restarts mean the app keeps crashing and is not available (scale to zero alone restarts nothing).
resource restartAlerts 'Microsoft.Insights/metricAlerts@2018-03-01' = [
  for appName in [names.api, names.ml]: if (!empty(alertEmail)) {
    name: '${appName}-restarts'
    location: 'global'
    properties: {
      description: '${appName} restarted more than twice in 15 minutes.'
      severity: 1
      enabled: true
      scopes: [resourceId('Microsoft.App/containerApps', appName)]
      evaluationFrequency: 'PT5M'
      windowSize: 'PT15M'
      criteria: {
        'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
        allOf: [
          {
            criterionType: 'StaticThresholdCriterion'
            name: 'restarts'
            metricNamespace: 'Microsoft.App/containerApps'
            metricName: 'RestartCount'
            operator: 'GreaterThan'
            threshold: 2
            timeAggregation: 'Maximum'
          }
        ]
      }
      actions: [{ actionGroupId: alertGroup.id }]
    }
    dependsOn: [api, ml]
  }
]

output apiUrl string = 'https://${apiFqdn}'
output webUrl string = 'https://${webFqdn}'
output keyVaultName string = keyVault.name
output postgresHost string = postgres.properties.fullyQualifiedDomainName
output migrateJobName string = migrateJob.name
// GitHub variable AZURE_CLIENT_ID of the CD pipeline.
output deployClientId string = deployIdentity.properties.clientId
