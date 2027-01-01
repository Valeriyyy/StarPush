// Hand-written mirror of the C# view classes in StarPush/ViewModels (ADR 0006). Keep the two in step.
export type PipelineStage = "orgConnection" | "primaryChannel" | "targetConnection" | "bindings";
export type StageStatus = "waiting" | "toDo" | "needsAttention" | "ok";
export type NavKey = "overview" | "orgConnection" | "channels" | "targetConnection" | "bindings";

export interface PageView<TPage> {
    shell: ShellView;
    page: TPage;
}

export interface ShellView {
    appName: string;
    currentNav: NavKey;
    nav: NavItemView[];
    /** Null when the Org Connection has never connected. */
    apiUsage: ApiUsageView | null;
}

/** How close the org is to its API request limit. */
export type ApiUsageLevel = "normal" | "warning" | "error";

/** API Usage and API Share in the left nav. Also the answer of GET api/api-usage, which the nav polls. */
export interface ApiUsageView {
    /** Null, like everything else about the org, until Salesforce has said. */
    used: number | null;
    limit: number | null;
    /** Never below zero, though used may pass limit. */
    left: number | null;
    /** How full the bar is, 0 to 100. */
    percent: number | null;
    level: ApiUsageLevel;
    updatedAt: string | null;
    /** When the reading will be old enough that refreshing it must be failing. */
    staleAt: string | null;
    share: number;
    shareWriteback: number;
    shareSetupAndChecks: number;
    /** When StarPush's count began, or null once it covers the full 24 hours. */
    shareSince: string | null;
    /** The count began when the application started, rather than at a Disconnect. */
    shareSinceStart: boolean;
}

export interface NavItemView {
    key: NavKey;
    label: string;
    href: string;
    stepNumber: number | null;
    status: StageStatus | null;
}

export interface OverviewView {
    stages: StageView[];
    nextStep: PipelineStage | null;
    allOk: boolean;
    /** Every Stage is OK, yet a direction of syncing is Blocked or Retrying. */
    notSyncing: boolean;
    workerStatus: WorkerStatusView;
}

export interface StageView {
    stage: PipelineStage;
    stepNumber: number;
    title: string;
    status: StageStatus;
    summary: string;
    problem: string | null;
    whatToDo: string | null;
    actionLabel: string | null;
    actionHref: string | null;
}

/** A Run State as the card shows it: the four Run States, plus the moment after startup before the first. */
export type RunStateView = "starting" | "idle" | "blocked" | "running" | "retrying";
export type RunDirection = "inbound" | "writeback";
export type IncidentKind = "retrying" | "blocked" | "checkpointDiscarded" | "writebackPositionLost" | "writebackChangesMissed" | "started" | "stopped";

/** The Overview's worker card. Also the answer of GET api/worker-status, which the card polls. */
export interface WorkerStatusView {
    startedAt: string;
    inbound: InboundRunView;
    /** Null when no Binding is Two-way. */
    writeback: WritebackRunView | null;
    /** The latest Incident of the last 24 hours. */
    latestIncident: IncidentView | null;
    /** How many more there were in the last 24 hours. */
    otherIncidents: number;
    inboundFailures: number;
    writebackFailures: number;
}

export interface InboundRunView {
    state: RunStateView;
    reason: string | null;
    nextAttemptAt: string | null;
    lastHeardAt: string | null;
    /** Running, but nothing heard from Salesforce for more than five minutes. */
    stale: boolean;
    eventsApplied: number;
    lastAppliedAt: string | null;
}

export interface WritebackRunView {
    state: RunStateView;
    reason: string | null;
    lastAppliedAt: string | null;
    /** How far behind, in a few words; only when it is worth a look. */
    lag: string | null;
}

export interface IncidentView {
    id: number;
    /** Null for the application starting or stopping. */
    direction: RunDirection | null;
    kind: IncidentKind;
    message: string;
    startedAt: string;
    /** Null while it is still going on. */
    endedAt: string | null;
    occurrences: number;
}

export interface IncidentsView {
    incidents: IncidentView[];
}

export interface PlaceholderView {
    title: string;
    description: string;
}

export type OrgConnectionPhase =
    | "notStarted" | "readyToApprove" | "needsConsumerSecret" | "approved" | "unverified" | "connected" | "failed";

export interface OrgConnectionView {
    phase: OrgConnectionPhase;
    details: OrgConnectionDetailsView | null;
    hasConsumerSecret: boolean;
    org: OrgView | null;
    callbackUrl: string;
    certificate: CertificateView | null;
    lastError: SalesforceErrorView | null;
    selfConfiguration: SelfConfigurationView | null;
    secretProtection: SecretProtectionView;
    notice: OrgConnectionNotice | null;
}

export interface OrgConnectionDetailsView {
    consumerKey: string;
    administeringUsername: string;
    runAsUsername: string;
    isSandbox: boolean;
}

export interface OrgView {
    orgId: string;
    orgUrl: string | null;
    lastConnectedAt: string | null;
}

export interface CertificateView {
    fingerprint: string;
    expiresAt: string | null;
    downloadHref: string;
}

export interface SalesforceErrorView {
    error: string;
    errorDescription: string;
    guidance: string | null;
    rawResponse: string;
    occurredAt: string | null;
}

export interface SelfConfigurationView {
    at: string;
    configured: boolean;
    summary: string;
    manualSteps: string[];
}

export type SecretProtectionStatus = "ready" | "notConfigured" | "unreadable";

export interface SecretProtectionView {
    status: SecretProtectionStatus;
    protectingKey: string;
    guidance: string | null;
}

export interface OrgConnectionNotice {
    kind: "success" | "error";
    message: string;
    error: SalesforceErrorView | null;
    orgMismatch: OrgMismatchView | null;
}

export interface OrgMismatchView {
    storedOrgId: string;
    discoveredOrgId: string;
}

// Channels pages (ChannelsView.cs, ChannelView.cs and their parts). Only Change Data Capture Channels ever appear.

export type StartingPoint = "latest" | "earliest";
export type BindingState = "incomplete" | "active" | "inactive";

export interface ChannelsView {
    orgConnectionReady: boolean;
    channels: ChannelRowView[];
    lastSyncedAt: string | null;
    notice: ChannelsNotice | null;
}

export interface ChannelRowView {
    id: number;
    label: string;
    fullName: string;
    isPrimary: boolean;
    memberCount: number;
    unboundCount: number;
    /** The Primary Channel's Checkpoint, or where it starts without one. Null for every other Channel. */
    streaming: string | null;
}

export interface ChannelView {
    orgConnectionReady: boolean;
    /** Null when there is no such Change Data Capture Channel. */
    channel: ChannelDetailView | null;
    notice: ChannelsNotice | null;
}

export interface ChannelDetailView {
    id: number;
    label: string;
    fullName: string;
    isPrimary: boolean;
    startingPoint: StartingPoint;
    checkpoint: CheckpointView | null;
    members: ChannelMemberView[];
}

export interface CheckpointView {
    savedAt: string;
    age: string;
    expiresIn: string;
    expired: boolean;
    canResume: boolean;
}

export interface ChannelMemberView {
    id: number;
    entity: string;
    filterExpression: string | null;
    enrichedFields: string[];
    binding: MemberBindingView | null;
}

export interface MemberBindingView {
    id: number;
    targetTable: string;
    state: BindingState;
}

export interface NewChannelView {
    orgConnectionReady: boolean;
    primaryChannelFullName: string | null;
    makePrimaryByDefault: boolean;
}

export interface ChannelsNotice {
    kind: "success" | "error";
    message: string;
    resync: ResyncReport | null;
}

/** Also the body of POST api/PlatformEventManagement/resync. */
export interface ResyncReport {
    channelsAdded: string[];
    channelsRemoved: string[];
    channelsRelabelled: string[];
    membersAdded: ResyncMemberChange[];
    membersRemoved: ResyncMemberChange[];
    primaryChannelRemoved: string | null;
    hasChanges: boolean;
}

export interface ResyncMemberChange {
    channel: string;
    selectedEntity: string;
    bindingSetInactive: string | null;
}

// Target Connection page (TargetConnectionView.cs).

export type TargetConnectionPhase = "notStarted" | "connected" | "incomplete" | "failed";

export interface TargetConnectionView {
    phase: TargetConnectionPhase;
    /** Null when nothing is stored (notStarted). */
    connection: TargetConnectionDetailsView | null;
    engines: EngineView[];
    /** What a repoint would destroy, echoed back as its confirmation. */
    bindings: number;
    fieldMappings: number;
    /** Bindings exist: engine, host, database name and file path change only through a repoint. */
    identityLocked: boolean;
    orgConnectionOk: boolean;
    secretProtection: SecretProtectionView;
}

/** Every stored detail but the password. */
export interface TargetConnectionDetailsView {
    /** The API's engine name ("Postgres", "SqlServer", ...), sent back unchanged on save. */
    engine: string;
    host: string | null;
    port: number | null;
    databaseName: string | null;
    username: string | null;
    filePath: string | null;
    options: Record<string, string>;
    hasPassword: boolean;
    lastConnectedAt: string | null;
    lastError: TargetDatabaseErrorView | null;
    /** Null until a Replication Credential is entered. */
    replication: ReplicationCredentialView | null;
    /** True while this application has the database set up for Writeback. */
    writebackArmed: boolean;
}

/** The second login Writeback reads changes with. Its password is never shown. */
export interface ReplicationCredentialView {
    username: string;
    /** "Incomplete" (never proved), "Connected" or "Failed". */
    state: string;
    lastProvedAt: string | null;
    lastError: string | null;
}

export interface TargetDatabaseErrorView {
    message: string;
    rawResponse: string;
    occurredAt: string | null;
}

export interface EngineView {
    engine: string;
    isAvailable: boolean;
    unavailableReason: string | null;
    /** Whether a Binding on this engine can be Two-way. */
    supportsWriteback: boolean;
    fields: FieldView[];
}

export type FieldKindView = "string" | "int" | "bool" | "secret" | "choice";

export interface FieldView {
    name: string;
    label: string;
    kind: FieldKindView;
    required: boolean;
    default: string | null;
    choices: string[] | null;
}

// Bindings pages (BindingsView.cs, BindingView.cs and their parts). Every page waits, showing only `waiting`, until a Primary Channel and a usable
// Target Connection exist.

/** Where a Binding stands. needsAttention: was Active, forced back to Incomplete by the worker or an edit. */
export type BindingRowState = "unbound" | "incomplete" | "needsAttention" | "active" | "inactive";

export interface SetupStepView {
    title: string;
    problem: string;
    actionLabel: string;
    href: string;
}

export interface BindingsView {
    waiting: SetupStepView[];
    primaryChannelLabel: string | null;
    rows: BindingRowView[];
}

export interface BindingRowView {
    memberId: number;
    entity: string;
    /** Null, with the details below, when the Entity is not bound. */
    bindingId: number | null;
    targetTable: string | null;
    keyMappingColumn: string | null;
    fieldMappingCount: number;
    fieldCount: number | null;
    state: BindingRowState;
    href: string;
    twoWay: boolean;
    writebackFailureCount: number;
    inboundFailureCount: number;
}

export interface NewBindingView {
    waiting: SetupStepView[];
    /** Null when there is no such member on the Primary Channel. */
    member: NewBindingMemberView | null;
    tables: TargetTableOptionView[];
    targetError: TargetDatabaseErrorView | null;
}

export interface NewBindingMemberView {
    id: number;
    entity: string;
}

export interface TargetTableOptionView {
    schemaName: string | null;
    tableName: string;
    fullName: string;
    /** The Entity already bound to this table, which makes it unavailable. */
    boundEntity: string | null;
    nameMatches: boolean;
}

export interface BindingView {
    waiting: SetupStepView[];
    /** Null when there is no such Binding. */
    binding: BindingEditorView | null;
}

export interface BindingEditorView {
    id: number;
    entity: string;
    targetTable: string;
    state: Exclude<BindingRowState, "unbound">;
    /** The Primary Channel's member for this Entity, where binding again starts. */
    memberId: number | null;
    fieldMappingCount: number;
    keyMappingColumn: string | null;
    softDeleteEnabled: boolean;
    softDeleteColumnName: string | null;
    /** Null, with targetError set, when the Target Database could not be read. */
    target: BindingTargetView | null;
    targetError: TargetDatabaseErrorView | null;
    /** "Inbound" or "TwoWay", as stored. */
    syncDirection: SyncDirection;
    /** Null, with writebackError set, when Salesforce or the database could not be read for it. */
    writeback: WritebackSetup | null;
    writebackError: string | null;
    writebackFailures: WritebackFailure[];
    inboundFailures: InboundFailure[];
}

/** A change event that was skipped because it could not be applied, so the change is missing from the table. */
export interface InboundFailure {
    id: number;
    /** Null when the event's header could not be read. */
    changeType: string | null;
    /** Empty when the event could not be decoded far enough to say. */
    recordIds: string[];
    /** What went wrong, in the Binding's terms. */
    problem: string;
    /** What to do, in order; the last is always correcting the skipped record. */
    steps: string[];
    /** The error exactly as it was raised. */
    message: string;
    /** The column values that were being written, as JSON; "{}" when none reached the database. */
    valuesSent: string;
    firstFailedAt: string;
    lastFailedAt: string;
    attempts: number;
}

export interface BindingTargetView {
    fields: BindableField[];
    columns: TargetColumn[];
    /** Exactly the columns the soft delete setting accepts. */
    softDeleteColumns: string[];
    /** Offered, never applied, while there is no Key Mapping. */
    suggestedKeyColumn: string | null;
    /** Name matches a Binding with no Field Mappings starts its draft from. */
    prefill: FieldMapping[];
    /** The stored Binding's validation. */
    validation: BindingValidation;
}

// The api/Bindings DTOs the Bindings pages carry and send (BindingDTO, CreateBindingDTO and the rest in DTO/).

export interface BindableField {
    /** Flattened: a compound's parts appear as e.g. BillingAddressCity, never the compound itself. */
    name: string;
    fieldType: string;
    parentName: string | null;
    mappedColumnName: string | null;
    suggestedColumnName: string | null;
}

export interface TargetColumn {
    columnName: string;
    dataType: string;
    maxLength: number | null;
    isUnique: boolean;
    isPrimaryKey: boolean;
    mappedSalesforceFieldName: string | null;
}

export interface FieldMapping {
    salesforceFieldName: string;
    targetColumnName: string;
}

export type CompatibilityLevel = "Compatible" | "Warning" | "Error";

export interface CompatibilityResult {
    /** "MappedSFKey" for the Key Mapping, "SoftDelete" for the flag column, "" for an unmapped NOT NULL column. */
    salesforceFieldName: string;
    targetColumnName: string;
    fieldType: string;
    level: CompatibilityLevel;
    message: string;
}

/** Also the answer of POST api/Bindings/{id}/validate. */
export interface BindingValidation {
    bindingId: number;
    canActivate: boolean;
    blockers: string[];
    results: CompatibilityResult[];
}

// Writeback (the Writeback*DTO files in DTO/).

export type SyncDirection = "Inbound" | "TwoWay";
export type FieldDirection = "TwoWay" | "InboundOnly" | "WritebackOnly";

export interface WritebackSetup {
    bindingId: number;
    syncDirection: SyncDirection;
    /** False when Two-way cannot be chosen at all: the engine does not support it, or the server is too old. */
    canBeTwoWay: boolean;
    unavailableReason: string | null;
    writebackKeyColumn: string | null;
    writebackKeySalesforceField: string | null;
    keyColumnCandidates: string[];
    externalIdFields: string[];
    fields: WritebackField[];
    requiredFields: WritebackRequiredField[];
    /** What refuses Two-way as the Binding is now configured. */
    issues: WritebackIssue[];
    warnings: string[];
    /** What to know before changing which fields a Two-way Binding writes back. */
    mappingWarnings: string[];
}

export interface WritebackField {
    salesforceFieldName: string;
    targetColumnName: string;
    /** The field as the REST API names it (FirstName for NameFirstName); null when Salesforce does not report it. */
    restFieldName: string | null;
    /** The direction in effect. */
    direction: FieldDirection;
    /** The user's own choice, kept while a forced direction outranks it. */
    chosenDirection: FieldDirection;
    forced: boolean;
    reason: string | null;
}

export interface WritebackRequiredField {
    salesforceFieldName: string;
    label: string | null;
    type: string;
    defaultValue: string | null;
    allowedValues: string[];
}

export interface WritebackIssue {
    message: string;
    /** The SQL that fixes a database prerequisite, for a DBA to run. */
    sql: string | null;
}

/** The body of PUT api/Bindings/{id}/sync-direction. */
export interface SetSyncDirection {
    syncDirection: SyncDirection;
    writebackKeyColumn: string | null;
    writebackKeySalesforceField: string | null;
    fieldDirections: { salesforceFieldName: string; direction: FieldDirection }[];
    writebackDefaults: { salesforceFieldName: string; value: string }[];
}

export interface WritebackFailure {
    id: number;
    bindingId: number;
    writebackKeyValue: string | null;
    salesforceId: string | null;
    operation: "Create" | "Update";
    statusCodes: string;
    message: string;
    /** The field values sent, as JSON. */
    valuesSent: string;
    firstFailedAt: string;
    lastFailedAt: string;
    attempts: number;
}

/** The answer of POST api/Bindings/writeback-failures/{id}/retry. */
export interface WritebackRetry {
    outcome: "Succeeded" | "Failed" | "Discarded";
    message: string | null;
}

