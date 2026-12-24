export const MAX_UPLOAD_BYTES = 10_485_760;

export type PropertyStatus = 'Pending' | 'Hidden' | 'Published' | 'Rejected';

export type ApplicantCapacity =
  'Owner' | 'AuthorizedRepresentative' | 'Sublessor';

export type PropertyDocumentType =
  | 'OwnershipCertificate'
  | 'OtherOwnershipEvidence'
  | 'RentalAuthorization'
  | 'OriginalLease'
  | 'SubleaseClause'
  | 'SubleaseAuthorization';

export type PropertyRentalMode = 'ByRoom' | 'WholeProperty';

export type RoomStatus = 'Available' | 'Reserved' | 'Occupied' | 'Maintenance';

export type RoomPricingMode = 'Fixed' | 'ByOccupancy';

export type DepositMode = 'ByRentMonths' | 'FixedAmount';

export type ProvinceOption = {
  readonly code: string;
  readonly name: string;
};

export type WardOption = {
  readonly code: string;
  readonly name: string;
};

export type ContractTemplateOption = {
  readonly id: string;
  readonly name: string;
};

export type PropertyTypeOption = {
  readonly code: string;
  readonly name: string;
  readonly rentalMode: PropertyRentalMode;
};

export type UploadReceipt = {
  readonly uploadId: string;
  readonly contentType: string;
  readonly size: number;
  readonly expiresAt: string;
};

export type OwnedPropertySummary = {
  readonly id: string;
  readonly name: string;
  readonly status: PropertyStatus;
  readonly version: number;
};

export type PropertyDetail = {
  readonly id: string;
  readonly name: string;
  readonly description: string;
  readonly propertyTypeCode: string;
  readonly addressLine: string;
  readonly wardCode: string;
  readonly provinceCode: string | null;
  readonly latitude: number;
  readonly longitude: number;
  readonly status: PropertyStatus;
  readonly monthlyRent: number | null;
  readonly rejectedReason: string | null;
  readonly reviewedAt: string | null;
  readonly version: number;
  readonly evidenceId: string;
  readonly submission: string;
};

export type PropertyDocumentItem = {
  readonly id: string;
  readonly documentType: string;
  readonly uploadedAt: string;
};

export type PropertyApplicationDetail = {
  readonly property: PropertyDetail;
  readonly applicantCapacity: ApplicantCapacity;
  readonly documents: readonly PropertyDocumentItem[];
  readonly screening: string;
  readonly screeningSimulated: boolean;
  readonly screeningNotice: string | null;
};

export type SubmitPropertyInput = {
  readonly propertyTypeCode: string;
  readonly name: string;
  readonly description: string;
  readonly addressLine: string;
  readonly provinceCode: string;
  readonly wardCode: string;
  readonly latitude: number;
  readonly longitude: number;
  readonly applicantCapacity: ApplicantCapacity;
  readonly documents: readonly {
    readonly uploadId: string;
    readonly documentType: PropertyDocumentType;
  }[];
  readonly monthlyRent: number | null;
  readonly expectedVersion?: number;
};

export type RoomPriceTier = {
  readonly occupantCount: number;
  readonly monthlyRent: number;
};

export type RoomDetail = {
  readonly id: string;
  readonly rentalPropertyId: string;
  readonly roomNumber: string;
  readonly floor: number;
  readonly areaM2: number;
  readonly maxOccupants: number;
  readonly status: RoomStatus;
  readonly isPublished: boolean;
  readonly pricingMode: RoomPricingMode;
  readonly monthlyRent: number | null;
  readonly priceTiers: readonly RoomPriceTier[];
};

export type SaveRoomInput = {
  readonly roomNumber: string;
  readonly floor: number;
  readonly areaM2: number;
  readonly maxOccupants: number;
  readonly pricingMode: RoomPricingMode;
  readonly monthlyRent: number | null;
  readonly priceTiers: readonly RoomPriceTier[];
};

export type SaveRoomPricingInput = {
  readonly monthlyRent: number | null;
  readonly priceTiers: readonly RoomPriceTier[];
};

export type ListingMediaItem = {
  readonly id: string;
  readonly mediaType: string;
  readonly isCover: boolean;
  readonly url: string | null;
};

export type ListingGallery = {
  readonly coverMediaId: string | null;
  readonly items: readonly ListingMediaItem[];
};

export type RentalPolicyDetail = {
  readonly minRentalMonths: number;
  readonly maxRentalMonths: number | null;
  readonly paymentDay: number;
  readonly contractTemplateId: string;
  readonly rulesText: string | null;
  readonly depositMode: DepositMode;
  readonly depositMonths: number | null;
  readonly depositAmount: number | null;
};

export type SaveRentalPolicyInput = RentalPolicyDetail;

export type PropertyPublicationResult = {
  readonly id: string;
  readonly status: PropertyStatus;
  readonly updatedAt: string;
};

export type RoomPublicationResult = {
  readonly id: string;
  readonly rentalPropertyId: string;
  readonly status: RoomStatus;
  readonly isPublished: boolean;
  readonly updatedAt: string;
};

const propertyStatuses = new Set<string>([
  'Pending',
  'Hidden',
  'Published',
  'Rejected',
]);
const capacities = new Set<string>([
  'Owner',
  'AuthorizedRepresentative',
  'Sublessor',
]);
const rentalModes = new Set<string>(['ByRoom', 'WholeProperty']);
const roomStatuses = new Set<string>([
  'Available',
  'Reserved',
  'Occupied',
  'Maintenance',
]);
const pricingModes = new Set<string>(['Fixed', 'ByOccupancy']);
const depositModes = new Set<string>(['ByRentMonths', 'FixedAmount']);

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function isNonEmptyString(value: unknown): value is string {
  return typeof value === 'string' && value.trim().length > 0;
}

function isFiniteNumber(value: unknown): value is number {
  return typeof value === 'number' && Number.isFinite(value);
}

function isIsoDateTime(value: unknown): value is string {
  return typeof value === 'string' && Number.isFinite(Date.parse(value));
}

function isSafeImageUrl(value: unknown): value is string | null {
  if (value === null) return true;
  if (typeof value !== 'string' || !value.trim()) return false;
  try {
    const parsed = new URL(value, 'https://tronee.invalid');
    return parsed.protocol === 'https:' || parsed.protocol === 'http:';
  } catch {
    return false;
  }
}

export function parseProvinces(
  value: unknown,
): readonly ProvinceOption[] | null {
  if (!Array.isArray(value)) return null;
  const rows: ProvinceOption[] = [];
  for (const item of value) {
    if (
      !isRecord(item) ||
      !isNonEmptyString(item.code) ||
      !isNonEmptyString(item.name)
    ) {
      return null;
    }
    rows.push({ code: item.code, name: item.name });
  }
  return rows;
}

export function parseWards(value: unknown): readonly WardOption[] | null {
  return parseProvinces(value);
}

export function parseContractTemplates(
  value: unknown,
): readonly ContractTemplateOption[] | null {
  if (!Array.isArray(value)) return null;
  const rows: ContractTemplateOption[] = [];
  for (const item of value) {
    if (
      !isRecord(item) ||
      !isNonEmptyString(item.id) ||
      !isNonEmptyString(item.name)
    ) {
      return null;
    }
    rows.push({ id: item.id, name: item.name });
  }
  return rows;
}

export function parsePropertyTypes(
  value: unknown,
): readonly PropertyTypeOption[] | null {
  if (!Array.isArray(value)) return null;
  const rows: PropertyTypeOption[] = [];
  for (const item of value) {
    if (
      !isRecord(item) ||
      !isNonEmptyString(item.code) ||
      !isNonEmptyString(item.name) ||
      typeof item.rentalMode !== 'string' ||
      !rentalModes.has(item.rentalMode)
    ) {
      return null;
    }
    rows.push({
      code: item.code,
      name: item.name,
      rentalMode: item.rentalMode as PropertyRentalMode,
    });
  }
  return rows;
}

export function parseUploadReceipt(value: unknown): UploadReceipt | null {
  if (!isRecord(value)) return null;
  if (
    !isNonEmptyString(value.uploadId) ||
    !isNonEmptyString(value.contentType) ||
    !isFiniteNumber(value.size) ||
    value.size <= 0 ||
    !isIsoDateTime(value.expiresAt)
  ) {
    return null;
  }
  return {
    uploadId: value.uploadId,
    contentType: value.contentType,
    size: value.size,
    expiresAt: value.expiresAt,
  };
}

export function parseOwnedPropertySummaries(
  value: unknown,
): readonly OwnedPropertySummary[] | null {
  if (!Array.isArray(value)) return null;
  const rows: OwnedPropertySummary[] = [];
  for (const item of value) {
    if (
      !isRecord(item) ||
      !isNonEmptyString(item.id) ||
      !isNonEmptyString(item.name) ||
      typeof item.status !== 'string' ||
      !propertyStatuses.has(item.status) ||
      !isFiniteNumber(item.version)
    ) {
      return null;
    }
    rows.push({
      id: item.id,
      name: item.name,
      status: item.status as PropertyStatus,
      version: item.version,
    });
  }
  return rows;
}

export function parsePropertyDetail(value: unknown): PropertyDetail | null {
  if (!isRecord(value)) return null;
  if (
    !isNonEmptyString(value.id) ||
    !isNonEmptyString(value.name) ||
    typeof value.description !== 'string' ||
    !isNonEmptyString(value.propertyTypeCode) ||
    !isNonEmptyString(value.addressLine) ||
    !isNonEmptyString(value.wardCode) ||
    !isFiniteNumber(value.latitude) ||
    !isFiniteNumber(value.longitude) ||
    typeof value.status !== 'string' ||
    !propertyStatuses.has(value.status) ||
    !(value.monthlyRent === null || isFiniteNumber(value.monthlyRent)) ||
    !(
      value.rejectedReason === null || typeof value.rejectedReason === 'string'
    ) ||
    !(value.reviewedAt === null || isIsoDateTime(value.reviewedAt)) ||
    !isFiniteNumber(value.version) ||
    !isNonEmptyString(value.evidenceId) ||
    !isNonEmptyString(value.submission)
  ) {
    return null;
  }
  const provinceCode =
    typeof value.provinceCode === 'string' && value.provinceCode.trim()
      ? value.provinceCode
      : null;
  return {
    id: value.id,
    name: value.name,
    description: value.description,
    propertyTypeCode: value.propertyTypeCode,
    addressLine: value.addressLine,
    wardCode: value.wardCode,
    provinceCode,
    latitude: value.latitude,
    longitude: value.longitude,
    status: value.status as PropertyStatus,
    monthlyRent: value.monthlyRent,
    rejectedReason: value.rejectedReason,
    reviewedAt: value.reviewedAt,
    version: value.version,
    evidenceId: value.evidenceId,
    submission: value.submission,
  };
}

export function parsePropertyApplicationDetail(
  value: unknown,
): PropertyApplicationDetail | null {
  if (!isRecord(value)) return null;
  const property = parsePropertyDetail(value.property);
  if (
    !property ||
    typeof value.applicantCapacity !== 'string' ||
    !capacities.has(value.applicantCapacity) ||
    !Array.isArray(value.documents) ||
    !isNonEmptyString(value.screening)
  ) {
    return null;
  }
  const documents: PropertyDocumentItem[] = [];
  for (const doc of value.documents) {
    if (
      !isRecord(doc) ||
      !isNonEmptyString(doc.id) ||
      !isNonEmptyString(doc.documentType) ||
      !isIsoDateTime(doc.uploadedAt)
    ) {
      return null;
    }
    documents.push({
      id: doc.id,
      documentType: doc.documentType,
      uploadedAt: doc.uploadedAt,
    });
  }
  if (
    value.screeningSimulated !== undefined &&
    typeof value.screeningSimulated !== 'boolean'
  ) {
    return null;
  }
  if (
    value.screeningNotice !== undefined &&
    value.screeningNotice !== null &&
    typeof value.screeningNotice !== 'string'
  ) {
    return null;
  }
  return {
    property,
    applicantCapacity: value.applicantCapacity as ApplicantCapacity,
    documents,
    screening: value.screening,
    screeningSimulated: value.screeningSimulated === true,
    screeningNotice:
      typeof value.screeningNotice === 'string' ? value.screeningNotice : null,
  };
}

function parsePriceTiers(value: unknown): readonly RoomPriceTier[] | null {
  if (!Array.isArray(value)) return null;
  const tiers: RoomPriceTier[] = [];
  for (const item of value) {
    if (
      !isRecord(item) ||
      !isFiniteNumber(item.occupantCount) ||
      !Number.isInteger(item.occupantCount) ||
      item.occupantCount <= 0 ||
      !isFiniteNumber(item.monthlyRent) ||
      item.monthlyRent <= 0
    ) {
      return null;
    }
    tiers.push({
      occupantCount: item.occupantCount,
      monthlyRent: item.monthlyRent,
    });
  }
  return tiers;
}

export function parseRoomDetail(value: unknown): RoomDetail | null {
  if (!isRecord(value)) return null;
  const priceTiers = parsePriceTiers(value.priceTiers);
  if (
    !isNonEmptyString(value.id) ||
    !isNonEmptyString(value.rentalPropertyId) ||
    !isNonEmptyString(value.roomNumber) ||
    !isFiniteNumber(value.floor) ||
    !isFiniteNumber(value.areaM2) ||
    !isFiniteNumber(value.maxOccupants) ||
    typeof value.status !== 'string' ||
    !roomStatuses.has(value.status) ||
    typeof value.isPublished !== 'boolean' ||
    typeof value.pricingMode !== 'string' ||
    !pricingModes.has(value.pricingMode) ||
    !(value.monthlyRent === null || isFiniteNumber(value.monthlyRent)) ||
    !priceTiers
  ) {
    return null;
  }
  return {
    id: value.id,
    rentalPropertyId: value.rentalPropertyId,
    roomNumber: value.roomNumber,
    floor: value.floor,
    areaM2: value.areaM2,
    maxOccupants: value.maxOccupants,
    status: value.status as RoomStatus,
    isPublished: value.isPublished,
    pricingMode: value.pricingMode as RoomPricingMode,
    monthlyRent: value.monthlyRent,
    priceTiers,
  };
}

export function parseListingMediaItem(value: unknown): ListingMediaItem | null {
  if (!isRecord(value)) return null;
  if (
    !isNonEmptyString(value.id) ||
    !isNonEmptyString(value.mediaType) ||
    typeof value.isCover !== 'boolean' ||
    !isSafeImageUrl(value.url)
  ) {
    return null;
  }
  return {
    id: value.id,
    mediaType: value.mediaType,
    isCover: value.isCover,
    url: value.url,
  };
}

export function parseListingGallery(value: unknown): ListingGallery | null {
  if (!isRecord(value)) return null;
  if (
    !(value.coverMediaId === null || isNonEmptyString(value.coverMediaId)) ||
    !Array.isArray(value.items)
  ) {
    return null;
  }
  const items: ListingMediaItem[] = [];
  for (const entry of value.items) {
    const parsed = parseListingMediaItem(entry);
    if (!parsed) return null;
    items.push(parsed);
  }
  return {
    coverMediaId: value.coverMediaId,
    items,
  };
}

export function parseRentalPolicy(value: unknown): RentalPolicyDetail | null {
  if (!isRecord(value)) return null;
  if (
    !isFiniteNumber(value.minRentalMonths) ||
    !(
      value.maxRentalMonths === null || isFiniteNumber(value.maxRentalMonths)
    ) ||
    !isFiniteNumber(value.paymentDay) ||
    !isNonEmptyString(value.contractTemplateId) ||
    !(value.rulesText === null || typeof value.rulesText === 'string') ||
    typeof value.depositMode !== 'string' ||
    !depositModes.has(value.depositMode) ||
    !(value.depositMonths === null || isFiniteNumber(value.depositMonths)) ||
    !(value.depositAmount === null || isFiniteNumber(value.depositAmount))
  ) {
    return null;
  }
  return {
    minRentalMonths: value.minRentalMonths,
    maxRentalMonths: value.maxRentalMonths,
    paymentDay: value.paymentDay,
    contractTemplateId: value.contractTemplateId,
    rulesText: value.rulesText,
    depositMode: value.depositMode as DepositMode,
    depositMonths: value.depositMonths,
    depositAmount: value.depositAmount,
  };
}

export function parsePropertyPublicationResult(
  value: unknown,
): PropertyPublicationResult | null {
  if (!isRecord(value)) return null;
  if (
    !isNonEmptyString(value.id) ||
    typeof value.status !== 'string' ||
    !propertyStatuses.has(value.status) ||
    !isIsoDateTime(value.updatedAt)
  ) {
    return null;
  }
  return {
    id: value.id,
    status: value.status as PropertyStatus,
    updatedAt: value.updatedAt,
  };
}

export function parseRoomPublicationResult(
  value: unknown,
): RoomPublicationResult | null {
  if (!isRecord(value)) return null;
  if (
    !isNonEmptyString(value.id) ||
    !isNonEmptyString(value.rentalPropertyId) ||
    typeof value.status !== 'string' ||
    !roomStatuses.has(value.status) ||
    typeof value.isPublished !== 'boolean' ||
    !isIsoDateTime(value.updatedAt)
  ) {
    return null;
  }
  return {
    id: value.id,
    rentalPropertyId: value.rentalPropertyId,
    status: value.status as RoomStatus,
    isPublished: value.isPublished,
    updatedAt: value.updatedAt,
  };
}
