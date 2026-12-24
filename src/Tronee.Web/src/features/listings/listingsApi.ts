export type ListingImage = {
  readonly id: string;
  // Null when the image has no address that a browser may load.
  readonly url: string | null;
};
export type PriceTier = {
  readonly occupantCount: number;
  readonly monthlyRent: number;
};
export type RoomStatus = 'Available' | 'Reserved' | 'Occupied' | 'Maintenance';
export type RoomSummary = {
  readonly id: string;
  readonly roomNumber: string;
  readonly floor: number;
  readonly areaM2: number;
  readonly maxOccupants: number;
  readonly status: RoomStatus;
  readonly pricingMode: 'Fixed' | 'ByOccupancy';
  readonly monthlyRent: number | null;
  readonly priceTiers: readonly PriceTier[];
  readonly cover: ListingImage | null;
};
export type RoomListing = Omit<RoomSummary, 'cover'> & {
  readonly images: readonly ListingImage[];
};
export type PropertyListing = {
  readonly id: string;
  readonly rentalMode: 'ByRoom' | 'WholeProperty';
  readonly name: string;
  readonly description: string;
  readonly rulesText: string | null;
  readonly address: string;
  readonly monthlyRent: number | null;
  readonly images: readonly ListingImage[];
  readonly rooms: readonly RoomSummary[];
};

export class ListingError extends Error {
  readonly kind: 'not-found' | 'invalid' | 'failed';

  constructor(kind: ListingError['kind']) {
    super(kind);
    this.kind = kind;
  }
}

type Fields = Record<string, unknown>;

function invalid(): never {
  throw new ListingError('invalid');
}

function fields(value: unknown): Fields {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
    ? (value as Fields)
    : invalid();
}

function list<T>(value: unknown, read: (item: unknown) => T): T[] {
  return Array.isArray(value) ? value.map(read) : invalid();
}

function text(value: unknown): string {
  return typeof value === 'string' && value.trim() ? value : invalid();
}

function optionalText(value: unknown): string | null {
  return value === null || value === undefined ? null : text(value);
}

function amount(value: unknown): number {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0
    ? value
    : invalid();
}

function optionalAmount(value: unknown): number | null {
  return value === null || value === undefined ? null : amount(value);
}

function oneOf<T extends string>(value: unknown, allowed: readonly T[]): T {
  return allowed.find((item) => item === value) ?? invalid();
}

// The API gives an absolute https address, or null. One bad address costs one
// image, not the page.
function imageUrl(value: unknown): string | null {
  if (typeof value !== 'string' || !URL.canParse(value)) return null;
  return new URL(value).protocol === 'https:' ? value : null;
}

function image(value: unknown): ListingImage {
  const item = fields(value);
  return { id: text(item.id), url: imageUrl(item.url) };
}

// The cover comes first. Only ordinary images are shown.
function images(value: unknown): ListingImage[] {
  return list(value, fields)
    .filter((item) => item.mediaType === 'Image')
    .map(image);
}

function roomFields(item: Fields) {
  return {
    id: text(item.id),
    roomNumber: text(item.roomNumber),
    floor: Number.isInteger(item.floor) ? (item.floor as number) : invalid(),
    areaM2: amount(item.areaM2),
    maxOccupants: amount(item.maxOccupants),
    status: oneOf(item.status, [
      'Available',
      'Reserved',
      'Occupied',
      'Maintenance',
    ]),
    pricingMode: oneOf(item.pricingMode, ['Fixed', 'ByOccupancy']),
    monthlyRent: optionalAmount(item.monthlyRent),
    priceTiers: list(item.priceTiers, (value) => {
      const tier = fields(value);
      return {
        occupantCount: amount(tier.occupantCount),
        monthlyRent: amount(tier.monthlyRent),
      };
    }),
  };
}

// The readers name each public field. Anything else in a response is dropped.
function readRoom(value: unknown): RoomListing {
  const item = fields(value);
  return { ...roomFields(item), images: images(item.media) };
}

function readProperty(value: unknown): PropertyListing {
  const item = fields(value);
  return {
    id: text(item.id),
    rentalMode: oneOf(item.rentalMode, ['ByRoom', 'WholeProperty']),
    name: text(item.name),
    description: text(item.description),
    rulesText: optionalText(item.rulesText),
    address: [
      text(item.addressLine),
      optionalText(item.wardName),
      optionalText(item.provinceName),
    ]
      .filter(Boolean)
      .join(', '),
    monthlyRent: optionalAmount(item.monthlyRent),
    images: images(item.media),
    rooms: list(item.rooms, (entry) => {
      const room = fields(entry);
      return {
        ...roomFields(room),
        cover: room.cover ? image(room.cover) : null,
      };
    }),
  };
}

const guid = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;

// Everyone sees the same listing, so no token goes with the request. Cookies do:
// Development sits behind Cloudflare Access, which knows a visitor by a cookie.
async function read(ids: readonly string[], path: string, signal: AbortSignal) {
  if (!ids.every((id) => guid.test(id))) throw new ListingError('not-found');
  const response = await fetch(path, {
    credentials: 'same-origin',
    cache: 'no-store',
    redirect: 'error',
    signal: AbortSignal.any([signal, AbortSignal.timeout(15_000)]),
  });
  if (response.status === 404) throw new ListingError('not-found');
  if (!response.ok) throw new ListingError('failed');
  try {
    return (await response.json()) as unknown;
  } catch (error) {
    if (error instanceof SyntaxError) invalid();
    throw error;
  }
}

export async function getProperty(propertyId: string, signal: AbortSignal) {
  const path = `/api/public/properties/${propertyId}`;
  return readProperty(await read([propertyId], path, signal));
}

export async function getRoom(
  propertyId: string,
  roomId: string,
  signal: AbortSignal,
) {
  const path = `/api/public/properties/${propertyId}/rooms/${roomId}`;
  return readRoom(await read([propertyId, roomId], path, signal));
}
