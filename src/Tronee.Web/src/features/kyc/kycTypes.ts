export type KycStatus =
  'Unverified' | 'Pending' | 'Verified' | 'Expired' | 'Revoked';

export type KycScenario = 'Approved' | 'Rejected' | 'ExpiredDocument';

export type KycSessionStatus =
  'InProgress' | 'Succeeded' | 'Failed' | 'Expired';

export type KycIdentitySummary = {
  readonly provider: string;
  readonly providerReference: string;
  readonly legalName: string;
  readonly documentType: string;
  readonly issuingCountry: string;
  readonly documentExpiresOn: string;
  readonly verifiedAt: string;
  readonly revokedAt: string | null;
  readonly isExpired: boolean;
};

export type KycSessionView = {
  readonly sessionId: string;
  readonly provider: string;
  readonly providerSessionId: string;
  readonly status: KycSessionStatus;
  readonly startedAt: string;
  readonly expiresAt: string | null;
  readonly completedAt: string | null;
};

export type KycStatusResponse = {
  readonly simulated: true;
  readonly notice: string;
  readonly hasCurrentKyc: boolean;
  readonly status: KycStatus;
  readonly identity: KycIdentitySummary | null;
  readonly activeSession: KycSessionView | null;
};

export type KycStartSessionResponse = {
  readonly simulated: true;
  readonly notice: string;
  readonly reused: boolean;
  readonly session: KycSessionView;
};

export type KycSessionDetailResponse = {
  readonly simulated: true;
  readonly notice: string;
  readonly session: KycSessionView;
};

export type KycCompleteSessionResponse = {
  readonly simulated: true;
  readonly notice: string;
  readonly scenario: KycScenario;
  readonly hasCurrentKyc: boolean;
  readonly status: KycStatus;
  readonly session: KycSessionView;
  readonly identity: KycIdentitySummary | null;
};

export type KycStatusRead =
  | { readonly kind: 'unavailable' }
  | { readonly kind: 'available'; readonly data: KycStatusResponse };

const validStatuses = new Set<string>([
  'Unverified',
  'Pending',
  'Verified',
  'Expired',
  'Revoked',
]);

const validScenarios = new Set<string>([
  'Approved',
  'Rejected',
  'ExpiredDocument',
]);

const validSessionStatuses = new Set<string>([
  'InProgress',
  'Succeeded',
  'Failed',
  'Expired',
]);

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function isNonEmptyString(value: unknown): value is string {
  return typeof value === 'string' && value.trim().length > 0;
}

function isIsoDateTime(value: unknown): value is string {
  return typeof value === 'string' && Number.isFinite(Date.parse(value));
}

function isIsoDate(value: unknown): value is string {
  return typeof value === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(value);
}

export function isValidKycIdentity(
  value: unknown,
): value is KycIdentitySummary {
  if (!isRecord(value)) return false;
  return (
    isNonEmptyString(value.provider) &&
    isNonEmptyString(value.providerReference) &&
    isNonEmptyString(value.legalName) &&
    isNonEmptyString(value.documentType) &&
    isNonEmptyString(value.issuingCountry) &&
    isIsoDate(value.documentExpiresOn) &&
    isIsoDateTime(value.verifiedAt) &&
    (value.revokedAt === null || isIsoDateTime(value.revokedAt)) &&
    typeof value.isExpired === 'boolean'
  );
}

export function isValidKycSession(value: unknown): value is KycSessionView {
  if (!isRecord(value)) return false;
  return (
    isNonEmptyString(value.sessionId) &&
    isNonEmptyString(value.provider) &&
    isNonEmptyString(value.providerSessionId) &&
    typeof value.status === 'string' &&
    validSessionStatuses.has(value.status) &&
    isIsoDateTime(value.startedAt) &&
    (value.expiresAt === null || isIsoDateTime(value.expiresAt)) &&
    (value.completedAt === null || isIsoDateTime(value.completedAt))
  );
}

function hasSimulatedHeader(
  value: unknown,
): value is Record<string, unknown> & { simulated: true; notice: string } {
  return (
    isRecord(value) &&
    value.simulated === true &&
    isNonEmptyString(value.notice)
  );
}

export function isValidKycStatusResponse(
  value: unknown,
): value is KycStatusResponse {
  if (!hasSimulatedHeader(value)) return false;
  return (
    typeof value.hasCurrentKyc === 'boolean' &&
    typeof value.status === 'string' &&
    validStatuses.has(value.status) &&
    (value.identity === null || isValidKycIdentity(value.identity)) &&
    (value.activeSession === null || isValidKycSession(value.activeSession))
  );
}

export function isValidKycStartResponse(
  value: unknown,
): value is KycStartSessionResponse {
  if (!hasSimulatedHeader(value)) return false;
  return typeof value.reused === 'boolean' && isValidKycSession(value.session);
}

export function isValidKycSessionDetailResponse(
  value: unknown,
): value is KycSessionDetailResponse {
  if (!hasSimulatedHeader(value)) return false;
  return isValidKycSession(value.session);
}

export function isValidKycCompleteResponse(
  value: unknown,
): value is KycCompleteSessionResponse {
  if (!hasSimulatedHeader(value)) return false;
  return (
    typeof value.scenario === 'string' &&
    validScenarios.has(value.scenario) &&
    typeof value.hasCurrentKyc === 'boolean' &&
    typeof value.status === 'string' &&
    validStatuses.has(value.status) &&
    isValidKycSession(value.session) &&
    (value.identity === null || isValidKycIdentity(value.identity))
  );
}
