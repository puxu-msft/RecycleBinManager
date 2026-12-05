export type ItemHealthStatus = 'normal' | 'orphan_i' | 'orphan_r' | 'corrupted_i';
export type EntryType = 'file' | 'directory' | 'unknown';
export type ConflictStrategy = 'skip' | 'rename' | 'overwrite';
export type ExtractMode = 'preserve_structure' | 'flat';
export type ElevationOutcome = 'none' | 'elevated' | 'cancelled' | 'failed';

export interface SystemStatus {
  instanceId: string;
  isAdministrator: boolean;
  currentUser: string;
  isSupervised: boolean;
  canElevateRestart: boolean;
  lastElevationOutcome: ElevationOutcome;
  lastElevationMessage?: string | null;
  hasAccessRestrictions: boolean;
  restrictedVolumeCount: number;
  restrictedUserBinCount: number;
  restrictedDetails: string[];
}

export interface ElevateRestartResponse {
  accepted: boolean;
  status: string;
  instanceId: string;
  auditId?: string | null;
  message: string;
}

export interface VolumeInfo {
  rootPath: string;
  volumeLabel: string;
  driveType: string;
  fileSystem: string;
  totalSizeBytes: number;
  availableFreeSpaceBytes: number;
  isReady: boolean;
  recycleBinExists: boolean;
  recycleBinAccessible: boolean;
  accessError?: string | null;
  recycleBinPath: string;
  itemCount: number;
  totalRecycleSizeBytes: number;
  userBinCount: number;
  lastScannedAtUtc?: string | null;
}

export interface UserBinInfo {
  volumeRoot: string;
  sid: string;
  accountName?: string | null;
  isResolved: boolean;
  isAccessible: boolean;
  accessError?: string | null;
  binPath: string;
  itemCount: number;
  totalSizeBytes: number;
}

export interface NativeIFileMetadata {
  version?: number | null;
  rawHeader: number;
  originalSizeBytes: number;
  rawDeletionFileTime: number;
  deletedAtUtc?: string | null;
  originalPath?: string | null;
  fileByteLength: number;
  isValid: boolean;
  parseError?: string | null;
}

export interface RecycleItem {
  id: string;
  volumeRoot: string;
  fileSystem: string;
  sid: string;
  accountName?: string | null;
  isSidResolved: boolean;
  recycleKey: string;
  healthStatus: ItemHealthStatus;
  entryType: EntryType;
  iFileVersion?: number | null;
  originalName: string;
  originalPath: string;
  originalDirectory: string;
  extension: string;
  sizeBytes: number;
  actualDiskSizeBytes?: number | null;
  childItemCount?: number | null;
  deletedAtUtc?: string | null;
  hasIFile: boolean;
  iFilePath?: string | null;
  hasRFile: boolean;
  rFilePath?: string | null;
  isReparsePoint: boolean;
  rFileLastWriteUtc?: string | null;
  nativeMetadata?: NativeIFileMetadata | null;
}

export interface StatBucket {
  key: string;
  label: string;
  subLabel?: string | null;
  count: number;
  sizeBytes: number;
}

export interface StatsResponse {
  totalItems: number;
  totalSizeBytes: number;
  fileCount: number;
  directoryCount: number;
  normalCount: number;
  orphanICount: number;
  orphanRCount: number;
  corruptedICount: number;
  byVolume: StatBucket[];
  byUser: StatBucket[];
  topExtensions: StatBucket[];
  byAge: StatBucket[];
  byHealth: StatBucket[];
}

export interface OverviewResponse {
  scannedAtUtc: string;
  scanDurationMs: number;
  isAdministrator: boolean;
  currentUser: string;
  instanceId: string;
  isSupervised: boolean;
  canElevateRestart: boolean;
  lastElevationOutcome: ElevationOutcome;
  lastElevationMessage?: string | null;
  hasAccessRestrictions: boolean;
  restrictedVolumeCount: number;
  restrictedUserBinCount: number;
  restrictedDetails: string[];
  volumes: VolumeInfo[];
  userBins: UserBinInfo[];
  stats: StatsResponse;
}

export interface SortCriterion {
  field: string;
  direction: 'asc' | 'desc';
}

export interface ItemFilter {
  volumes?: string[];
  sids?: string[];
  fileSystems?: string[];
  entryTypes?: string[];
  healthStatuses?: string[];
  iVersions?: number[];
  includeExtensions?: string[];
  excludeExtensions?: string[];
  search?: string;
  searchTarget?: 'all' | 'name' | 'path' | 'recycleKey';
  useRegex?: boolean;
  caseSensitive?: boolean;
  minSizeBytes?: number | null;
  maxSizeBytes?: number | null;
  deletedAfterUtc?: string | null;
  deletedBeforeUtc?: string | null;
  deletedWithinDays?: number | null;
  deletedOlderThanDays?: number | null;
}

export interface ItemQueryRequest {
  filter?: ItemFilter;
  sort?: SortCriterion[];
  page?: number;
  pageSize?: number;
}

export interface ItemQueryResponse {
  items: RecycleItem[];
  totalCount: number;
  totalSizeBytes: number;
  page: number;
  pageSize: number;
  totalPages: number;
  scannedAtUtc: string;
}

export interface SelectIdsResponse {
  ids: string[];
  totalCount: number;
  totalSizeBytes: number;
}

export interface PresetDefinition {
  id: string;
  name: string;
  description?: string | null;
  isBuiltIn: boolean;
  filter: ItemFilter;
  sort: SortCriterion[];
  createdAtUtc: string;
  updatedAtUtc: string;
}

export interface RestorePrecheckItem {
  itemId: string;
  originalName: string;
  originalPath: string;
  volumeRoot: string;
  sizeBytes: number;
  canRestore: boolean;
  targetExists: boolean;
  parentDirectoryMissing: boolean;
  reason?: string | null;
}

export interface RestorePrecheckResponse {
  items: RestorePrecheckItem[];
  restorableCount: number;
  conflictCount: number;
  missingParentCount: number;
  unrestorableCount: number;
}

export interface DeleteSummaryResponse {
  totalCount: number;
  totalSizeBytes: number;
  directoryCount: number;
  orphanCount: number;
  byVolume: StatBucket[];
}

export interface BatchItemResult {
  itemId: string;
  originalName: string;
  status: 'succeeded' | 'skipped' | 'failed';
  outputPath?: string | null;
  message?: string | null;
  requiresElevation?: boolean;
}

export interface BatchOperationResponse {
  auditId?: string | null;
  totalRequested: number;
  succeededCount: number;
  skippedCount: number;
  failedCount: number;
  requiresElevation?: boolean;
  results: BatchItemResult[];
}

export interface DirectoryEntryItem {
  name: string;
  relativePath: string;
  isDirectory: boolean;
  isReparsePoint: boolean;
  sizeBytes: number;
  lastWriteUtc: string;
  extension: string;
}

export interface DirectoryBrowseResponse {
  itemId: string;
  currentRelativePath: string;
  entries: DirectoryEntryItem[];
  totalEntries: number;
  page: number;
  pageSize: number;
  hasMore: boolean;
}

export interface FilePreviewResponse {
  itemId: string;
  relativePath: string;
  fileName: string;
  kind: 'text' | 'image' | 'binary' | 'unsupported' | 'error';
  content?: string | null;
  imageUrl?: string | null;
  mimeType?: string | null;
  fileSizeBytes: number;
  truncated: boolean;
  message?: string | null;
  requiresElevation?: boolean;
}

export interface DiskUsageMeasureResponse {
  itemId: string;
  actualDiskSizeBytes: number;
  childItemCount: number;
  reparsePointSkippedCount: number;
}

export type AuditOperationType = 'delete' | 'restore' | 'extract' | 'elevate';
export type AuditRecordStatus = 'succeeded' | 'partial' | 'failed' | 'skipped' | 'accepted' | 'rejected';
export type AuditNodeKind = 'prefix' | 'file' | 'directory' | 'reparse_point' | 'unknown';

export interface NativeFileIdentity {
  kind: string;
  volumeSerialNumber: string;
  fileId: string;
}

export interface AuditRequestParameters {
  conflictStrategy?: ConflictStrategy | null;
  extractMode?: ExtractMode | null;
  targetDirectory?: string | null;
  deleteAfterExtract?: boolean | null;
  isSupervised?: boolean | null;
  accepted?: boolean | null;
  httpStatusCode?: number | null;
  message?: string | null;
}

export interface AuditTreeNode {
  name: string;
  nodeKind: AuditNodeKind;
  isVirtualPrefix?: boolean;
  isOperationTarget?: boolean;
  isReparsePoint?: boolean;
  sizeBytes: number;
  recordedSizeBytes?: number | null;
  descendantFileCount?: number | null;
  descendantDirectoryCount?: number | null;
  descendantReparsePointCount?: number | null;
  createdAtUtc?: string | null;
  lastWriteAtUtc?: string | null;
  lastAccessAtUtc?: string | null;
  deletedAtUtc?: string | null;
  attributes?: string | null;
  extension?: string | null;
  hardLinkCount?: number | null;
  nativeIdentity?: NativeFileIdentity | null;
  itemId?: string | null;
  volumeRoot?: string | null;
  fileSystem?: string | null;
  sid?: string | null;
  accountName?: string | null;
  isSidResolved?: boolean | null;
  recycleKey?: string | null;
  iFileVersion?: number | null;
  healthStatus?: ItemHealthStatus | null;
  hasIFile?: boolean | null;
  hasRFile?: boolean | null;
  iFilePath?: string | null;
  rFilePath?: string | null;
  resultStatus?: 'succeeded' | 'skipped' | 'failed' | null;
  outputPath?: string | null;
  resultMessage?: string | null;
  requiresElevation?: boolean | null;
  metadataError?: string | null;
  children?: AuditTreeNode[] | null;
}

export interface AuditRecordSummary {
  auditId: string;
  schemaVersion: number;
  metadataPolicy: string;
  operationType: AuditOperationType;
  status: AuditRecordStatus;
  startedAtUtc: string;
  completedAtUtc: string;
  durationMs: number;
  actorUser: string;
  isAdministrator: boolean;
  machineName: string;
  instanceId?: string | null;
  requestParameters?: AuditRequestParameters | null;
  requestedCount: number;
  succeededCount: number;
  skippedCount: number;
  failedCount: number;
  requiresElevation: boolean;
  totalNodeCount: number;
  totalFileCount: number;
  totalDirectoryCount: number;
  totalReparsePointCount: number;
  totalSizeBytes: number;
  volumes: string[];
  sids: string[];
  samplePaths: string[];
  detailFile?: string | null;
  uncompressedBytes: number;
  compressedBytes: number;
}

export interface AuditRecordDetailResponse {
  summary: AuditRecordSummary;
  roots: AuditTreeNode[];
  appliedSearch?: string | null;
  matchedNodeCount?: number | null;
}

export interface AuditQueryRequest {
  operationTypes?: AuditOperationType[];
  statuses?: AuditRecordStatus[];
  search?: string;
  fromUtc?: string | null;
  toUtc?: string | null;
  page?: number;
  pageSize?: number;
}

export interface AuditQueryResponse {
  items: AuditRecordSummary[];
  totalCount: number;
  page: number;
  pageSize: number;
  totalPages: number;
  storageDirectory: string;
  recentRingBufferCount: number;
  recentRingBufferCapacity: number;
}
