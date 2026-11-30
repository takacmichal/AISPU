// Blob Storage of the trained ML models (#469; ADR #198 and #201). main.bicep uses it as a module.
// It can also be deployed alone, without touching the apps, jobs and database (infra/README.md).
targetScope = 'resourceGroup'

@description('Azure region.')
param location string = resourceGroup().location

@description('Prefix of all resource names, the same as in main.bicep.')
@minLength(3)
@maxLength(12)
param prefix string = 'solarops'

// The identity of the container apps; main.bicep creates it.
resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: '${prefix}-identity'
}

// Private and without account keys: access only through Entra ID roles.
resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: '${toLower(replace(prefix, '-', ''))}st${take(uniqueString(resourceGroup().id), 8)}'
  location: location
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    accessTier: 'Hot'
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: storage
  name: 'default'
}

resource container 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'models'
  properties: { publicAccess: 'None' }
}

// Storage Blob Data Reader on this container only.
var blobDataReaderRole = '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1'

resource modelReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(container.id, identity.id, blobDataReaderRole)
  scope: container
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', blobDataReaderRole)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

output storageAccountName string = storage.name
output containerUrl string = '${storage.properties.primaryEndpoints.blob}${container.name}'
