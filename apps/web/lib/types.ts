/**
 * Tipos compartidos con la API. Si en F2+ generamos clientes desde OpenAPI, este archivo
 * se reemplaza por el output del generador.
 */

export interface ProjectSummary {
  id: string;
  slug: string;
  name: string;
  description: string | null;
  color: string | null;
  icon: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface ProjectDetail {
  id: string;
  slug: string;
  name: string;
  description: string | null;
  color: string | null;
  icon: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface CreateProjectRequest {
  name: string;
  slug?: string;
  description?: string;
  color?: string;
  icon?: string;
}

export interface CreateProjectResponse {
  project: ProjectSummary;
  next_actions: { tool: string; why: string; suggested_args: unknown }[];
}

/* -------------------------------------------------------------------------- */
/* VMs (F2)                                                                   */
/* -------------------------------------------------------------------------- */

export type VmStatus = "Pending" | "Connected" | "Disconnected" | string;

export interface VmDto {
  id: string;
  slug: string;
  name: string;
  publicIp: string | null;
  privateIp: string | null;
  description: string | null;
  status: VmStatus;
  createdAt: string;
  updatedAt: string;
  lastConnectedAt: string | null;
  lastDisconnectedAt: string | null;
  hostname: string | null;
  kernelVersion: string | null;
  cpuModel: string | null;
  cpuCores: number | null;
  totalMemoryBytes: number | null;
  agentVersion: string | null;
  containerRuntime?: string | null;
  containerRuntimeVersion?: string | null;
  rootDiskTotalBytes?: number | null;
  rootDiskAvailableBytes?: number | null;
  /** F12.3 — opt-in al pool de previews. Default true. Serializa como camelCase. */
  acceptsPreviews?: boolean;
}

export interface RegisterVmRequest {
  name: string;
  slug?: string;
  publicIp?: string;
  privateIp?: string;
  description?: string;
}

export interface RegisterVmResponse {
  vmId: string;
  slug: string;
  name: string;
  tokenPlaintext: string;
  installScript: string;
}

/* --- F11.4 auto-install via SSH --- */

export type VmInstallStatus =
  | "NotInstalled"
  | "Installing"
  | "Installed"
  | "Failed";

export type SshAuthMethod = "key" | "password";

export interface AutoInstallSshRequest {
  host: string;
  port: number;
  user: string;
  authMethod: SshAuthMethod;
  value: string;
  expectedHostKeyFingerprint?: string | null;
}

export interface AutoInstallRequest {
  ssh?: AutoInstallSshRequest | null;
  installContainerRuntime: boolean;
  containerRuntime: "docker" | "podman";
  dryRun?: boolean;
  expectedHostKeyFingerprint?: string | null;
  rotateHostKey?: boolean;
}

export interface ProbeHostKeyResponse {
  port: number;
  hostKeyType: string | null;
  fingerprint: string | null;
  matchesPinned: boolean;
  pinnedFingerprint: string | null;
  success: boolean;
  warning?: string | null;
  errorCode?: string | null;
  errorMessage?: string | null;
}

export interface AutoInstallResponse {
  vmId: string;
  status: VmInstallStatus | "Planned";
  installUrl: string;
  streamHub: string;
  plan?: string | null;
  script?: string | null;
}

export interface InstallStatusResponse {
  vmId: string;
  status: VmInstallStatus;
  lastSeenAt: string | null;
  hasSavedCredentials: boolean;
  lastLogLines: string[];
}

export interface InstallScriptResponse {
  script: string;
  lines: string[];
  tokenPlaintext: string;
}

/** Payload del evento SignalR `VmInstallLog`. */
export interface VmInstallLogPayload {
  vmId: string;
  line: string;
  level: "info" | "warn" | "error" | "debug" | string;
  timestamp: string;
}

/** Payload del evento SignalR `VmInstallStatusChanged`. */
export interface VmInstallStatusChangedPayload {
  vmId: string;
  status: VmInstallStatus;
  errorCode: string | null;
  timestamp: string;
}

export interface VmMetricPoint {
  timestamp: string;
  cpuPercent: number;
  memoryUsedBytes: number;
  memoryTotalBytes: number;
  diskUsedBytes: number;
  diskTotalBytes: number;
  netBytesReceived: number;
  netBytesSent: number;
}

/**
 * Un contenedor del host con sus stats de uso. Lo devuelve GET /api/metrics/vms/{id}/containers
 * (carga inicial) y llega también en el evento SignalR `VmContainersUpdated` (mismo shape, dentro de
 * `ContainerListSnapshot.containers`). Incluye TODOS los contenedores del host (gestionados por
 * Aethra o no). Los campos de stats son null si el contenedor no corre o el runtime no los expone.
 */
export interface ContainerStat {
  id: string;
  name: string;
  image: string;
  status: string;
  state: string;
  createdAt: string;
  ports: number[];
  cpuPercent: number | null;
  memoryUsedBytes: number | null;
  memoryLimitBytes: number | null;
  netRxBytes: number | null;
  netTxBytes: number | null;
  blockReadBytes: number | null;
  blockWriteBytes: number | null;
  sizeRwBytes: number | null;
  sizeRootFsBytes: number | null;
}

/** Respuesta de GET /api/metrics/vms/{id}/containers: último snapshot de contenedores de la VM. */
export interface VmContainersDto {
  timestamp: string | null;
  containers: ContainerStat[];
}

/** Payload del evento SignalR `VmContainersUpdated` (ContainerListSnapshot). */
export interface ContainerListSnapshot {
  timestamp: string;
  containers: ContainerStat[];
}

/** Uso de disco de una tabla: bytes totales (heap+índices+TOAST) y filas estimadas. */
export interface TableDiskUsageDto {
  schema: string;
  table: string;
  totalBytes: number;
  estimatedRows: number;
}

/** Resumen de uso de disco de la base de datos central (GET /api/metrics/database). */
export interface DatabaseDiskUsageDto {
  databaseSizeBytes: number;
  tablesTotalBytes: number;
  tableCount: number;
  tables: TableDiskUsageDto[];
}

/* -------------------------------------------------------------------------- */
/* Reverse proxy routes (F3)                                                  */
/* -------------------------------------------------------------------------- */

export type CertStatus =
  | "none"
  | "pending"
  | "issued"
  | "failed"
  | "renewing";

export interface RouteDto {
  id: string;
  hostname: string;
  pathPrefix: string;
  backendUrl: string;
  tlsEnabled: boolean;
  certStatus: CertStatus;
  certExpiresAt: string | null;
  operationalOwnerType: string | null;
  operationalOwnerId: string | null;
  origin: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface CreateRouteRequest {
  hostname: string;
  pathPrefix?: string;
  backendUrl: string;
  tlsEnabled: boolean;
  operationalOwnerType?: string | null;
  operationalOwnerId?: string | null;
  origin?: string | null;
}

/* -------------------------------------------------------------------------- */
/* Managed services (F5)                                                      */
/* -------------------------------------------------------------------------- */

export type ManagedServiceStatus =
  | "provisioning"
  | "ready"
  | "failed"
  | "stopped";

export type ManagedServiceType = string;

export interface ManagedServiceSummaryDto {
  id: string;
  slug: string;
  name: string;
  type: ManagedServiceType;
  version: string;
  status: ManagedServiceStatus;
  targetVmId: string;
  containerName: string;
  bindingsCount: number;
}

export interface ManagedServiceDetailDto extends ManagedServiceSummaryDto {
  image: string;
  internalPort: number;
  networkName: string;
  exposedExternally: boolean;
  createdAt: string;
  updatedAt: string;
  provisionedAt: string | null;
  errorCode: string | null;
  errorMessage: string | null;
}

export interface ServiceTemplateDto {
  id: string;
  displayName: string;
  type: ManagedServiceType;
  version: string;
  image: string;
  internalPort: number;
  notes: string;
  category: string;
  description?: string | null;
  tags: string[];
  iconUrl?: string | null;
  bindingSupported: boolean;
  dependencies: string[];
  multiContainer: boolean;
}

export type BindingPermissions = "Owner" | "ReadWrite" | "ReadOnly";

export interface ServiceBindingDto {
  id: string;
  serviceId: string;
  instanceId: string;
  instanceSlug?: string;
  resourceName: string;
  permissions: BindingPermissions;
  envVarPrefix: string;
  hasMigrationsHook: boolean;
  createdAt: string;
  provisionedAt: string | null;
  revokedAt: string | null;
  lastRotatedAt: string | null;
}

export interface CreateServiceRequest {
  templateId: string;
  slug: string;
  name: string;
  targetVmId: string;
  exposedExternally?: boolean;
}

export interface CreateBindingRequest {
  instanceId: string;
  resourceName?: string;
  permissions: BindingPermissions;
  envVarPrefix?: string;
  migrationsHook?: {
    command: string;
    timeoutSeconds: number;
    failDeployOnError: boolean;
    runOn: "EachDeploy" | "FirstDeployOnly" | "ManualTrigger";
  };
}

/* -------------------------------------------------------------------------- */
/* Cloudflare DNS (F6)                                                        */
/* -------------------------------------------------------------------------- */

export type CloudflareZoneStatus =
  | "Unknown"
  | "Active"
  | "Pending"
  | "Suspended";

export type DnsRecordType = "A" | "AAAA" | "CNAME" | "TXT" | "MX";

export interface CloudflareZoneDto {
  id: string;
  externalZoneId: string;
  name: string;
  status: CloudflareZoneStatus;
  accountId: string;
  recordsCount: number;
  createdAt: string;
  updatedAt: string;
  lastSyncedAt: string | null;
}

export interface DnsRecordDto {
  id: string;
  zoneId: string;
  externalRecordId: string | null;
  type: DnsRecordType;
  name: string;
  content: string;
  ttl: number;
  proxied: boolean;
  comment: string | null;
  createdAt: string;
  updatedAt: string;
  syncedAt: string | null;
  lastError: string | null;
}

export interface CloudflareZoneDetailDto {
  id: string;
  externalZoneId: string;
  name: string;
  status: CloudflareZoneStatus;
  accountId: string;
  createdAt: string;
  updatedAt: string;
  lastSyncedAt: string | null;
  records: DnsRecordDto[];
}

export interface RegisterCloudflareZoneRequest {
  zoneId: string;
  apiToken: string;
}

export interface RotateCloudflareTokenRequest {
  apiToken: string;
}

export interface CreateDnsRecordRequest {
  type: DnsRecordType;
  name: string;
  content: string;
  ttl?: number;
  proxied?: boolean;
  comment?: string;
}

export interface UpdateDnsRecordRequest {
  content?: string;
  ttl?: number;
  proxied?: boolean;
  comment?: string;
}

/* -------------------------------------------------------------------------- */
/* Monitoring (F6)                                                            */
/* -------------------------------------------------------------------------- */

export type MonitorStatus = "Unknown" | "Up" | "Down" | "Degraded";

export type MonitorFreshness = "NeverObserved" | "Fresh" | "Stale";

export type MonitorHttpMethod = "GET" | "HEAD" | "POST";

export interface MonitorSummaryDto {
  id: string;
  slug: string;
  name: string;
  url: string;
  httpMethod: MonitorHttpMethod;
  intervalSec: number;
  timeoutMs: number;
  status: MonitorStatus;
  isEnabled: boolean;
  lastCheckedAt: string | null;
  /** Whether `status` still counts as evidence. Independent of what was observed. */
  freshness: MonitorFreshness;
  /** Age, in seconds, at which an observation of this monitor goes stale. */
  staleAfterSec: number;
  /** Seconds until the current observation goes stale; null if never observed. */
  staleInSec: number | null;
  consecutiveFailures: number;
  instanceId: string | null;
  projectId: string | null;
}

export interface MonitorDetailDto {
  id: string;
  slug: string;
  name: string;
  url: string;
  httpMethod: MonitorHttpMethod;
  expectedStatusCodes: number[];
  intervalSec: number;
  timeoutMs: number;
  headers: Record<string, string> | null;
  bodyTemplate: string | null;
  instanceId: string | null;
  projectId: string | null;
  isEnabled: boolean;
  status: MonitorStatus;
  lastCheckedAt: string | null;
  /** Whether `status` still counts as evidence. Independent of what was observed. */
  freshness: MonitorFreshness;
  /** Age, in seconds, at which an observation of this monitor goes stale. */
  staleAfterSec: number;
  /** Seconds until the current observation goes stale; null if never observed. */
  staleInSec: number | null;
  consecutiveFailures: number;
  createdAt: string;
  updatedAt: string;
}

export interface MonitorCheckDto {
  id: string;
  monitorId: string;
  timestamp: string;
  status: MonitorStatus;
  httpStatusCode: number | null;
  latencyMs: number | null;
  errorMessage: string | null;
  responseSnippet: string | null;
}

export interface MonitorOverviewDto {
  total: number;
  up: number;
  down: number;
  degraded: number;
  unknown: number;
  disabled: number;
  /** Enabled monitors whose last observation expired; not counted as up/down/degraded. */
  stale: number;
}

export interface CreateMonitorRequest {
  slug: string;
  name: string;
  url: string;
  httpMethod?: MonitorHttpMethod;
  expectedStatusCodes?: number[];
  intervalSec?: number;
  timeoutMs?: number;
  headers?: Record<string, string>;
  bodyTemplate?: string;
  instanceId?: string;
  projectId?: string;
}

export interface UpdateMonitorRequest {
  name?: string;
  url?: string;
  httpMethod?: MonitorHttpMethod;
  expectedStatusCodes?: number[];
  intervalSec?: number;
  timeoutMs?: number;
  headers?: Record<string, string>;
  clearHeaders?: boolean;
  bodyTemplate?: string;
  clearBodyTemplate?: boolean;
  instanceId?: string;
  clearInstanceId?: boolean;
  projectId?: string;
  clearProjectId?: boolean;
}

export interface MonitorStatusChangedPayload {
  monitorId: string;
  from: MonitorStatus;
  to: MonitorStatus;
  checkId: string;
  httpStatusCode: number | null;
  latencyMs: number | null;
  timestamp: string;
}

/* -------------------------------------------------------------------------- */
/* Notes (F6)                                                                 */
/* -------------------------------------------------------------------------- */
/* Convención: el API minimal-API de .NET 10 serializa con camelCase por      */
/* default. Los DTOs del módulo Notes los consumimos tal cual.                */

export type NoteScopeType = "Project" | "Environment" | "Application";

export interface NoteSummary {
  id: string;
  scopeType: NoteScopeType;
  scopeId: string;
  title: string;
  isPinned: boolean;
  imageCount: number;
  authorId: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface NoteImage {
  imageId: string;
  originalFilename: string;
  contentType: string;
  sizeBytes: number;
  uploadedAt: string;
  url: string;
}

export interface NoteDetail {
  id: string;
  scopeType: NoteScopeType;
  scopeId: string;
  title: string;
  markdownBody: string;
  isPinned: boolean;
  authorId: string | null;
  createdAt: string;
  updatedAt: string;
  images: NoteImage[];
}

export interface PinnedFactDto {
  id: string;
  scopeType: NoteScopeType;
  scopeId: string;
  key: string;
  value: string;
  isSecret: boolean;
  description: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface CreateNoteRequest {
  scopeType: NoteScopeType;
  scopeId: string;
  title: string;
  markdownBody: string;
}

export interface UpdateNoteRequest {
  title?: string;
  markdownBody?: string;
}

export interface UpsertPinnedFactRequest {
  scopeType: NoteScopeType;
  scopeId: string;
  key: string;
  value: string;
  isSecret: boolean;
  description?: string;
}

/* -------------------------------------------------------------------------- */
/* Identity — API keys                                                        */
/* -------------------------------------------------------------------------- */

export interface ApiKeySummary {
  id: string;
  name: string;
  keyPrefix: string;
  scopes: string[];
  createdAt: string;
  lastUsedAt?: string | null;
  expiresAt?: string | null;
  revokedAt?: string | null;
}

export interface CreateApiKeyResult extends ApiKeySummary {
  secret: string;
}

export interface CreateApiKeyRequest {
  name: string;
  scopes: string[];
  expiresAt?: string | null;
}

/* -------------------------------------------------------------------------- */
/* Identity — Users & Roles (F11.1 multi-user RBAC)                           */
/* -------------------------------------------------------------------------- */

export interface RoleRef {
  id: string;
  slug: string;
  displayName: string;
}

export interface UserSummary {
  id: string;
  email: string;
  displayName: string | null;
  roles: RoleRef[];
  isActive: boolean;
  lastLoginAt: string | null;
  createdAt: string;
  updatedAt: string;
  /** F12.3 — handle de GitHub (lo mapea el webhook handler de PR). */
  gitHubUsername?: string | null;
}

export interface CreatedUser {
  id: string;
  email: string;
  displayName: string | null;
  roles: RoleRef[];
}

export interface CreateUserRequest {
  email: string;
  password: string;
  displayName?: string | null;
  roleSlugs: string[];
}

export interface UpdateUserRequest {
  displayName?: string | null;
  roleSlugs?: string[];
}

export interface ResetPasswordRequest {
  newPassword: string;
}

export interface ResetPasswordResult {
  id: string;
  email: string;
}

export interface RoleDto {
  id: string;
  slug: string;
  displayName: string;
  scopes: string[];
  isSystem: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface CreatedRole {
  id: string;
  slug: string;
  displayName: string;
  scopes: string[];
}

export interface CreateRoleRequest {
  slug: string;
  displayName: string;
  scopes: string[];
}

export interface MeResponse {
  userId?: string | null;
  email: string;
  displayName: string | null;
  /** F12.3 — handle de GitHub del usuario actual (visible en profile). */
  gitHubUsername?: string | null;
  roles: string[];
  scopes: string[];
}

/* -------------------------------------------------------------------------- */
/* Settings (F9.1) — integrations, base domains, environments                 */
/* -------------------------------------------------------------------------- */
/* Convención: PascalCase en C# → camelCase en JSON (default de minimal APIs   */
/* de .NET 10). Por eso aquí usamos camelCase tal cual lo serializa la API.    */

export type IntegrationCredentialType =
  | "Cloudflare"
  | "GitHubPat"
  | "Smtp"
  | "Registry"
  | "GenericApiKey";

export interface IntegrationCredentialDto {
  id: string;
  name: string;
  type: IntegrationCredentialType;
  displayName: string;
  description: string | null;
  metadata: Record<string, string> | null;
  createdAt: string;
  rotatedAt: string | null;
  lastUsedAt: string | null;
}

export interface CreateIntegrationCredentialRequest {
  name: string;
  type: IntegrationCredentialType;
  displayName: string;
  plainValue: string;
  metadata?: Record<string, string> | null;
  description?: string | null;
}

export interface RotateIntegrationCredentialRequest {
  newPlainValue: string;
}

export interface BaseDomainDto {
  id: string;
  hostname: string;
  cloudflareZoneId: string | null;
  wildcardConfigured: boolean;
  isActive: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface CreateBaseDomainRequest {
  hostname: string;
  cloudflareZoneId?: string | null;
}

export interface EnvironmentDefinitionDto {
  id: string;
  slug: string;
  displayName: string;
  order: number;
  createdAt: string;
}

export interface CreateEnvironmentDefinitionRequest {
  slug: string;
  displayName: string;
  order?: number | null;
}

export interface ReorderEnvironmentDefinitionsRequest {
  ids: string[];
}

/* -------------------------------------------------------------------------- */
/* Multi-tenant (F9.5) — Projects/Templates/Clients/Instances + Build/Deploy  */
/* -------------------------------------------------------------------------- */
/* Convencion: PascalCase en C# -> camelCase en JSON. Estos DTOs replican los  */
/* contratos REST del backend (agente A10).                                    */

export interface ProjectSummaryV2 {
  id: string;
  slug: string;
  name: string;
  color: string;
  icon: string;
  createdAt: string;
}

export interface ProjectDetailV2 extends ProjectSummaryV2 {
  description: string | null;
  updatedAt: string;
  templateCount: number;
  clientCount: number;
}

export interface CreateProjectV2Request {
  slug: string;
  name: string;
  description?: string | null;
  color?: string;
  icon?: string;
}

export type BuildType = "Dockerfile" | "DockerCompose" | "Nixpacks";

export interface TemplateBuildArg {
  key: string;
  value: string;
}

export interface TemplateSummary {
  id: string;
  projectId: string;
  slug: string;
  name: string;
  description: string | null;
  gitRepoUrl: string;
  branch: string;
  buildType: BuildType;
  createdAt: string;
  updatedAt: string;
  /**
   * El backend (ListTemplatesQuery) no proyecta este contador en la summary.
   * Se mantiene opcional para las vistas que lo muestren cuando este disponible.
   */
  instanceCount?: number;
}

/**
 * F12.3 — fila del mapping Environment→Branch heredado por Instances que no setean TrackedRef.
 */
export interface TemplateEnvironmentMapping {
  environment: string;
  branch: string;
}

export interface TemplateDetail extends TemplateSummary {
  description: string | null;
  // El API serializa estos campos PLANOS (no anidados bajo source/build).
  baseDirectory: string;
  watchPaths: string[];
  accessTokenCredentialName: string | null;
  dockerfilePath: string | null;
  composeFilePath: string | null;
  buildArgs: TemplateBuildArg[];
  /** F12.3 — mapping branch-per-environment. Default vacio. */
  environmentMapping: TemplateEnvironmentMapping[];
  /** F12.3 — opt-in al auto-create de Instances ephemerals al recibir pull_request.opened. */
  autoPreviewPullRequests: boolean;
  /** F13 — servicios multi-contenedor (deploy nativo). Vacío = template single-build. */
  services: TemplateServiceDef[];
  webhookSecret?: string;
  createdAt: string;
  updatedAt: string;
}

/** F13 — un servicio multi-contenedor del template (deploy nativo). */
export interface TemplateServiceDef {
  name: string;
  image: string;
  port: number;
  pathPrefixes: string[];
  env: TemplateBuildArg[];
  /** "registry" (imagen prebuilt) o "git" (Aethra clona y construye). */
  buildMode: string;
  dockerfilePath: string | null;
  /** Hostname público propio del servicio (apps multi-host). null = host de la instancia. */
  hostname: string | null;
  /** Subdir usado como contexto de docker build de este servicio. null = raíz del repo. */
    buildContext: string | null;
    hostPort: number | null;
  /** F13.3 — volúmenes persistentes del servicio (ej. DataProtection keys). */
  volumes: TemplateServiceVolumeDef[];
}

/** F13.3 — un volumen persistente montado en un servicio del deploy nativo. */
export interface TemplateServiceVolumeDef {
  /** Nombre del named volume. Admite {instance} → slug. */
  name: string;
  containerPath: string;
  readOnly: boolean;
}

/** F13.9 — Cloudflare Tunnel gestionado remotamente (ingress por API, cero blip). */
export interface CloudflareTunnelDto {
  id: string;
  tunnelId: string;
  name: string;
  accountId: string;
  aethraService: string;
  fallbackService: string;
  fallbackNoTlsVerify: boolean;
  mode: "central_proxy" | "direct" | string;
  targetVmId: string | null;
  createdAt: string;
  updatedAt: string;
  lastSyncedAt: string | null;
  ingress: TunnelIngressRuleDto[];
}

/** Una regla de ingress del túnel (hostname null = catch-all). */
export interface TunnelIngressRuleDto {
  hostname: string | null;
  service: string;
  noTlsVerify: boolean;
}

export interface CreateTemplateRequest {
  slug: string;
  name: string;
  description?: string | null;
  source: {
    gitRepoUrl: string;
    branch: string;
    baseDirectory: string;
    watchPaths: string[];
  };
  build: {
    buildType: BuildType;
    dockerfilePath?: string | null;
    composeFilePath?: string | null;
    buildArgs: TemplateBuildArg[];
  };
}

export interface RotateWebhookSecretResponse {
  webhookSecret: string;
}

/**
 * F11.2 — Request body para `POST /api/templates/discover`. Inspecciona un repo y devuelve
 * que estrategia de build se puede usar (Dockerfile / DockerCompose / Nixpacks).
 */
export interface DiscoverTemplateRequest {
  gitRepoUrl: string;
  branch?: string | null;
}

/**
 * F11.2 — Respuesta del endpoint de discovery. `suggestedBuildType` se aplica al form para
 * prellenar el select; los puertos sugeridos se muestran como hint.
 */
export interface DiscoverTemplateResult {
  detectedLanguages: string[];
  hasDockerfile: boolean;
  hasCompose: boolean;
  hasNixpacksToml: boolean;
  suggestedBuildType: BuildType;
  exposedPorts: number[];
}

export interface ClientSummary {
  id: string;
  projectId: string;
  slug: string;
  displayName: string;
  description: string | null;
  contactEmail: string | null;
  billingTag: string | null;
  createdAt: string;
  updatedAt: string;
  /**
   * El backend (ListClientsQuery) no proyecta este contador en la summary.
   * Se mantiene opcional para las vistas que lo muestren cuando este disponible.
   */
  instanceCount?: number;
}

export interface ClientDetail extends ClientSummary {
  description: string | null;
  contactEmail: string | null;
  billingTag: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface CreateClientRequest {
  slug: string;
  displayName: string;
  description?: string | null;
  contactEmail?: string | null;
  billingTag?: string | null;
}

export type PortProtocol = "Tcp" | "Udp";

export interface InstancePort {
  containerPort: number;
  hostPort: number | null;
  protocol: PortProtocol;
}

export interface InstanceVolume {
  name: string;
  containerPath: string;
  readOnly: boolean;
}

export interface InstanceHealthcheck {
  test: string[];
  intervalSeconds: number;
  retries: number;
  timeoutSeconds: number | null;
  startPeriodSeconds: number | null;
}

export interface InstanceSummary {
  id: string;
  templateId: string;
  clientId: string;
  clientSlug: string;
  slug: string;
  environment: string;
  targetVmId: string;
  containerName: string;
  autoDeployOnNewBuild: boolean;
  autoHostname: string | null;
  customDomain: string | null;
  primaryPort: number | null;
  createdAt: string;
  updatedAt: string;
  /** F12.3 — git ref que esta Instance trackea explicitamente (null = cascade). */
  trackedRef?: string | null;
  /** F12.3 — ref efectivo tras aplicar la cascada Template.EnvironmentMapping → DefaultBranch. */
  effectiveTrackedRef?: string | null;
  /** F12.3 — true si la Instance es ephemeral (PR preview). */
  isEphemeral?: boolean;
  /** F12.3 — UserId Aethra del creador (autor del PR para previews). */
  createdByUserId?: string | null;
}

export interface InstanceDetail extends InstanceSummary {
  ports: InstancePort[];
  volumes: InstanceVolume[];
  healthcheck: InstanceHealthcheck | null;
  createdAt: string;
  updatedAt: string;
  /** F12.3 — expira (para safety net del cleanup background). */
  expiresAt?: string | null;
  /**
   * OT-009 — hostname por servicio fijado en esta instancia (gana sobre el del template).
   * Se edita por API/MCP: PUT|DELETE /api/instances/{id}/service-hostnames/{service}.
   */
  serviceHostnames?: InstanceServiceHostname[] | null;
}

export interface InstanceServiceHostname {
  serviceName: string;
  hostname: string;
}

export interface CreateInstanceRequest {
  clientId: string;
  slug: string;
  environment: string;
  targetVmId: string;
  ports: InstancePort[];
  volumes: InstanceVolume[];
  healthcheck?: InstanceHealthcheck | null;
  autoDeployOnNewBuild: boolean;
  customDomain?: string | null;
  /** F12.3 — opcional. Default heredado de la cascada. */
  trackedRef?: string | null;
}

export interface SetCustomDomainRequest {
  customDomain: string | null;
}

export interface SetCustomDomainResponse {
  customDomain: string | null;
}

export interface BuildSummary {
  id: string;
  templateId: string;
  gitSha: string;
  gitRef: string;
  trigger: string;
  status: string;
  createdAt: string;
  finishedAt: string | null;
  imageRef: string | null;
}

export interface BuildDetail extends BuildSummary {
  triggeredBy: string | null;
  startedAt: string | null;
  buildDurationMs: number | null;
  errorCode: string | null;
  errorMessage: string | null;
}

export interface BuildLogChunk {
  seq: number;
  timestamp: string;
  stream: string;
  line: string;
}

export interface DeploymentSummary {
  id: string;
  buildId: string;
  instanceId: string;
  trigger: string;
  triggeredBy: string | null;
  status: string;
  createdAt: string;
  startedAt: string | null;
  finishedAt: string | null;
  durationSeconds: number | null;
  oldContainerId: string | null;
  newContainerId: string | null;
  oldImageRef: string | null;
  newImageRef: string;
  errorCode: string | null;
  errorMessage: string | null;
  failedAtStage: string | null;
}

export type DeploymentDetail = DeploymentSummary;

/* -------------------------------------------------------------------------- */
/* Notifications (F11.3A)                                                     */
/* -------------------------------------------------------------------------- */

export type NotificationChannelType =
  | "Slack"
  | "Discord"
  | "Telegram"
  | "Email"
  | "Webhook";

export type NotificationDeliveryStatus = "Pending" | "Sent" | "Failed";

export interface NotificationChannelDto {
  id: string;
  name: string;
  type: NotificationChannelType;
  isActive: boolean;
  eventFilters: string[];
  config: unknown | null;
  createdAt: string;
  updatedAt: string;
  lastDeliveredAt: string | null;
}

export interface NotificationDeliveryDto {
  id: string;
  channelId: string;
  channelName: string;
  eventType: string;
  status: NotificationDeliveryStatus;
  attempts: number;
  error: string | null;
  createdAt: string;
  sentAt: string | null;
}

export interface TestChannelResultDto {
  success: boolean;
  error: string | null;
  attemptedAt: string;
}

export const NOTIFICATION_EVENT_TYPES = [
  "monitor.down",
  "monitor.recovered",
  "build.failed",
  "deployment.failed",
  "deployment.rolled_back",
  "cert.expired",
  "cert.failed",
  "machine.disconnected",
  "machine.connected",
] as const;

/* -------------------------------------------------------------------------- */
/* Service backups (F11.3B)                                                   */
/* -------------------------------------------------------------------------- */

export type ServiceBackupStatus = "Running" | "Completed" | "Failed";

export interface ServiceBackupDto {
  id: string;
  serviceId: string;
  startedAt: string;
  finishedAt: string | null;
  status: ServiceBackupStatus;
  sizeBytes: number | null;
  destinationPath: string;
  errorMessage: string | null;
}

export interface BackupPolicyDto {
  cronExpression: string;
  retentionCount: number;
  destination: string;
}

/* -------------------------------------------------------------------------- */
/* Scoped env vars & secrets                                                  */
/* -------------------------------------------------------------------------- */
/* Convencion: PascalCase en C# -> camelCase en JSON. El scope se direcciona   */
/* por query string (scopeType ∈ project|template|client|instance).            */

export type EnvScopeType = "project" | "template" | "client" | "instance";

export interface ScopedEnvVarDto {
  key: string;
  value: string;
  isBuildTime: boolean;
  isRuntime: boolean;
  source: string;
  scopeType: EnvScopeType;
  scopeId: string;
  createdAt: string;
  updatedAt: string;
}

export interface ScopedSecretDto {
  key: string;
  hasValue: boolean;
  source: string;
  scopeType: EnvScopeType;
  scopeId: string;
  createdAt: string;
  updatedAt: string;
}

/* -------------------------------------------------------------------------- */
/* Scheduled jobs (F12.1A)                                                    */
/* -------------------------------------------------------------------------- */

export type ScheduledJobRunStatus =
  | "Running"
  | "Completed"
  | "Failed"
  | "TimedOut"
  | "Cancelled";

export interface ScheduledJobDto {
  id: string;
  serviceId: string;
  name: string;
  description: string | null;
  command: string;
  cronExpression: string;
  timeZone: string;
  enabled: boolean;
  maxConcurrent: number;
  timeoutSeconds: number;
  lastRunAt: string | null;
  nextRunAt: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface ScheduledJobRunDto {
  id: string;
  jobId: string;
  startedAt: string;
  finishedAt: string | null;
  status: ScheduledJobRunStatus;
  exitCode: number | null;
  stdout: string | null;
  stderr: string | null;
  durationMs: number | null;
}

/* -------------------------------------------------------------------------- */
/* Operations read models                                                     */
/* -------------------------------------------------------------------------- */

export interface AppOverviewDto {
  id: string;
  name: string;
  slug: string;
  gitRepoUrl: string;
  defaultBranch: string;
  portfolioId: string;
  portfolioName: string;
  portfolioSlug: string;
  tenantCount: number;
  environments: string[];
  appEnvironmentCount: number;
  status: string;
  latestReleaseId: string | null;
  latestReleaseAt: string | null;
  issueCount: number;
}

export interface AppEnvironmentOverviewDto {
  id: string;
  slug: string;
  appId: string;
  appName: string;
  appSlug: string;
  portfolioId: string | null;
  portfolioName: string;
  portfolioSlug: string;
  tenantId: string;
  tenantName: string;
  tenantSlug: string;
  environment: string;
  machineId: string;
  machineName: string;
  machineStatus: string;
  publicUrl: string | null;
  trackedRef: string | null;
  latestReleaseId: string | null;
  latestReleaseStatus: string | null;
  latestReleaseAt: string | null;
  monitorId: string | null;
  monitorStatus: string | null;
  healthStatus: string;
  issueCount: number;
  isEphemeral: boolean;
}

export interface AppEnvironmentEffectiveConfigDto {
  appEnvironmentId: string;
  appEnvironmentSlug: string;
  appId: string;
  appName: string;
  portfolioId: string | null;
  portfolioName: string | null;
  tenantId: string;
  tenantName: string;
  environment: string;
  lastDeployedAt: string | null;
  driftCount: number;
  scopes: EffectiveConfigScopeDto[];
  items: EffectiveConfigItemDto[];
}

export interface EffectiveConfigScopeDto {
  scopeType: string;
  scopeId: string;
  label: string;
  rank: number;
}

export interface EffectiveConfigItemDto {
  kind: "env" | "secret" | string;
  key: string;
  value: string | null;
  hasValue: boolean;
  isBuildTime: boolean;
  isRuntime: boolean;
  updatedAt: string;
  changedSinceLastDeploy: boolean;
  changeAction: "redeploy" | "restart" | "review" | string;
  winningScopeType: string;
  winningScopeId: string;
  winningScopeLabel: string;
  source: string | null;
  overriddenCount: number;
  sources: EffectiveConfigSourceDto[];
}

export interface EffectiveConfigSourceDto {
  scopeType: string;
  scopeId: string;
  scopeLabel: string;
  source: string | null;
  updatedAt: string;
  wins: boolean;
}

export interface ReleaseTargetDto {
  deploymentId: string;
  appEnvironmentId: string;
  appEnvironmentSlug: string;
  tenantId: string | null;
  tenantName: string;
  environment: string;
  status: string;
  errorCode: string | null;
  errorMessage: string | null;
}

export interface ReleaseOverviewDto {
  id: string;
  buildId: string;
  appId: string | null;
  appName: string;
  appSlug: string;
  portfolioId: string | null;
  portfolioName: string;
  gitSha: string;
  shortSha: string;
  gitRef: string;
  trigger: string;
  triggeredBy: string | null;
  status: string;
  buildStatus: string;
  targetCount: number;
  completedCount: number;
  failedCount: number;
  activeCount: number;
  createdAt: string;
  startedAt: string | null;
  finishedAt: string | null;
  imageRef: string | null;
  errorCode: string | null;
  errorMessage: string | null;
  targets: ReleaseTargetDto[];
}

export interface PublicEndpointRouteDto {
  routeId: string;
  pathPrefix: string;
  backendUrl: string;
  certStatus: CertStatus;
  certExpiresAt: string | null;
  operationalOwnerType: string | null;
  operationalOwnerId: string | null;
  origin: string | null;
}

export interface PublicEndpointOverviewDto {
  hostname: string;
  url: string;
  appEnvironmentId: string | null;
  appEnvironmentSlug: string | null;
  appId: string | null;
  appName: string | null;
  tenantId: string | null;
  tenantName: string | null;
  environment: string | null;
  machineId: string | null;
  ownerStatus: string;
  healthStatus: string;
  dnsConfigured: boolean;
  dnsTarget: string | null;
  expectedDnsTarget: string | null;
  tunnelConfigured: boolean;
  tunnelName: string | null;
  tlsEnabled: boolean;
  monitorId: string | null;
  monitorStatus: string | null;
  issues: string[];
  routes: PublicEndpointRouteDto[];
}

export interface PublicAccessStateDto {
  appEnvironmentId: string;
  appEnvironmentSlug: string;
  appId: string | null;
  appName: string | null;
  tenantId: string | null;
  tenantName: string | null;
  environment: string;
  desiredHostname: string | null;
  desiredUrl: string | null;
  desiredSource: string;
  reconciliationPolicy: string;
  edgeTlsPolicy: string;
  healthStatus: string;
  nextAction: string;
  dnsConfigured: boolean;
  dnsTarget: string | null;
  expectedDnsTarget: string | null;
  tunnelConfigured: boolean;
  tunnelName: string | null;
  routeConfigured: boolean;
  tlsEnabled: boolean;
  monitorConfigured: boolean;
  monitorStatus: string | null;
  routes: PublicEndpointRouteDto[];
  issues: string[];
}

export interface PublicAccessReconcileActionDto {
  kind: string;
  status: "planned" | "applied" | "skipped" | "failed" | "blocked" | string;
  message: string;
  resourceId: string | null;
  errorCode: string | null;
  errorMessage: string | null;
}

export interface PublicAccessReconcileResultDto {
  appEnvironmentId: string;
  dryRun: boolean;
  applied: boolean;
  actions: PublicAccessReconcileActionDto[];
  state: PublicAccessStateDto;
}

export interface PublicEndpointOwnerAssignmentResultDto {
  dryRun: boolean;
  endpointCount: number;
  routeCount: number;
  actions: PublicAccessReconcileActionDto[];
}

export interface PublicAccessVerificationCheckDto {
  kind: string;
  status: "passed" | "failed" | "blocked" | string;
  label: string;
  target: string | null;
  httpStatusCode: number | null;
  latencyMs: number | null;
  responseSnippet: string | null;
  errorMessage: string | null;
}

export interface PublicAccessVerificationResultDto {
  appEnvironmentId: string;
  status: "passed" | "failed" | "partial" | "blocked" | string;
  checks: PublicAccessVerificationCheckDto[];
  state: PublicAccessStateDto;
}

export interface MachineWorkloadDto {
  appEnvironmentId: string;
  appEnvironmentSlug: string;
  appId: string;
  appName: string;
  tenantId: string;
  tenantName: string;
  environment: string;
  healthStatus: string;
  latestReleaseStatus: string | null;
  publicUrl: string | null;
  issueCount: number;
  isEphemeral: boolean;
}

export interface MachineOverviewDto {
  id: string;
  name: string;
  slug: string;
  status: string;
  readinessStatus: string;
  readinessReason: string;
  appEnvironmentCount: number;
  failingAppEnvironmentCount: number;
  deployingAppEnvironmentCount: number;
  previewAppEnvironmentCount: number;
  acceptsPreviews: boolean;
  containerRuntime: string | null;
  containerRuntimeVersion: string | null;
  totalMemoryBytes: number | null;
  rootDiskTotalBytes: number | null;
  rootDiskAvailableBytes: number | null;
  runtimeSocketAccessible: boolean | null;
  dataVolumePath: string | null;
  dataVolumeTotalBytes: number | null;
  dataVolumeAvailableBytes: number | null;
  lastConnectedAt: string | null;
  lastSeenAt: string | null;
  updatedAt: string;
  workloads: MachineWorkloadDto[];
}

export interface GlobalSearchResultDto {
  type: string;
  title: string;
  subtitle: string;
  href: string;
  status: string | null;
  badge: string | null;
  score: number;
  metadata?: Record<string, string | null>;
}

export interface CertificateDto {
  id: string;
  hostname: string;
  status: CertStatus;
  issuedAt: string | null;
  notBefore: string | null;
  notAfter: string | null;
  renewAfter: string | null;
  lastError: string | null;
}

export interface OperationalPoliciesDto {
  publicAccess: EnvironmentPolicyDto[];
  machineReadiness: OperationalThresholdDto[];
  release: OperationalThresholdDto[];
}

export interface EnvironmentPolicyDto {
  environment: string;
  reconciliationPolicy: string;
  edgeTlsPolicy: string;
  monitorRequired: boolean;
  description: string;
}

export interface OperationalThresholdDto {
  key: string;
  value: string;
  description: string;
}

export interface DataServiceBindingOverviewDto {
  id: string;
  appEnvironmentId: string;
  appEnvironmentSlug: string | null;
  appId: string | null;
  appName: string | null;
  portfolioId: string | null;
  portfolioName: string | null;
  tenantId: string | null;
  tenantName: string | null;
  environment: string | null;
  resourceName: string;
  permissions: string;
  envVarPrefix: string;
  hasMigrationsHook: boolean;
  status: string;
  createdAt: string;
  provisionedAt: string | null;
  revokedAt: string | null;
  lastRotatedAt: string | null;
}

export interface DataServiceOverviewDto {
  id: string;
  slug: string;
  name: string;
  type: string;
  version: string;
  status: string;
  machineId: string;
  containerName: string;
  exposedExternally: boolean;
  createdAt: string;
  updatedAt: string;
  provisionedAt: string | null;
  lastBackupAt: string | null;
  lastRestoredAt: string | null;
  errorCode: string | null;
  errorMessage: string | null;
  activeBindingCount: number;
  bindings: DataServiceBindingOverviewDto[];
}

export interface OperationalIssueDto {
  id: string;
  code: string;
  severity: string;
  title: string;
  resourceType: string;
  resourceId: string;
  appEnvironmentId: string | null;
  appId: string | null;
  appName: string | null;
  tenantName: string | null;
  environment: string | null;
  lastSeenAt: string | null;
  suggestedAction: string;
  suggestedHref: string | null;
}
