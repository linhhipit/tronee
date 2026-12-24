import { accountResponse } from '../identity/identityApi.ts';
import type { AccountRequest } from '../identity/accountRequest.ts';
import { encodeSegment, invalidResponse } from './propertyApi.ts';
import {
  parseListingGallery,
  parseListingMediaItem,
  parseRoomDetail,
  parseRoomPublicationResult,
  type ListingGallery,
  type ListingMediaItem,
  type PropertyStatus,
  type RoomDetail,
  type RoomPublicationResult,
  type RoomStatus,
  type SaveRoomInput,
  type SaveRoomPricingInput,
} from './propertyTypes.ts';

export async function listOwnedRooms(
  request: AccountRequest,
  propertyId: string,
  signal: AbortSignal,
): Promise<readonly RoomDetail[]> {
  const raw = await accountResponse<unknown>(
    await request(`/api/properties/${encodeSegment(propertyId)}/rooms`, {
      signal,
    }),
  );
  if (!Array.isArray(raw)) invalidResponse();
  return raw.map((item: unknown) => parseRoomDetail(item) ?? invalidResponse());
}

export async function createRoom(
  request: AccountRequest,
  propertyId: string,
  input: SaveRoomInput,
  signal?: AbortSignal,
): Promise<RoomDetail> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/rooms`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(input),
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseRoomDetail(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function getOwnedRoom(
  request: AccountRequest,
  propertyId: string,
  roomId: string,
  signal?: AbortSignal,
): Promise<RoomDetail> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/rooms/${encodeSegment(roomId)}`,
    {
      method: 'GET',
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseRoomDetail(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function updateRoomDraft(
  request: AccountRequest,
  propertyId: string,
  roomId: string,
  input: SaveRoomInput,
  signal?: AbortSignal,
): Promise<RoomDetail> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/rooms/${encodeSegment(roomId)}/draft`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(input),
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseRoomDetail(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function saveRoomPricing(
  request: AccountRequest,
  propertyId: string,
  roomId: string,
  input: SaveRoomPricingInput,
  signal?: AbortSignal,
): Promise<RoomDetail> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/rooms/${encodeSegment(roomId)}/pricing`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(input),
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseRoomDetail(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function listRoomMedia(
  request: AccountRequest,
  propertyId: string,
  roomId: string,
  signal?: AbortSignal,
): Promise<ListingGallery> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/rooms/${encodeSegment(roomId)}/media`,
    {
      method: 'GET',
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseListingGallery(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function registerRoomMedia(
  request: AccountRequest,
  propertyId: string,
  roomId: string,
  uploadId: string,
  makeCover = false,
  signal?: AbortSignal,
): Promise<ListingMediaItem> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/rooms/${encodeSegment(roomId)}/media`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ uploadId, mediaType: 'Image', makeCover }),
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseListingMediaItem(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function selectRoomCover(
  request: AccountRequest,
  propertyId: string,
  roomId: string,
  mediaId: string,
  signal?: AbortSignal,
): Promise<ListingGallery> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/rooms/${encodeSegment(roomId)}/media/${encodeSegment(mediaId)}/cover`,
    {
      method: 'POST',
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseListingGallery(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function deleteRoomMedia(
  request: AccountRequest,
  propertyId: string,
  roomId: string,
  mediaId: string,
  signal?: AbortSignal,
): Promise<ListingGallery> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/rooms/${encodeSegment(roomId)}/media/${encodeSegment(mediaId)}`,
    {
      method: 'DELETE',
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseListingGallery(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function setRoomPublication(
  request: AccountRequest,
  propertyId: string,
  roomId: string,
  published: boolean,
  signal?: AbortSignal,
): Promise<RoomPublicationResult> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/rooms/${encodeSegment(roomId)}/publication`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ published }),
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseRoomPublicationResult(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

// Visitors see a room only while its property is public too. Null is a property
// status that could not be read.
export function roomVisibility(
  room: Pick<RoomDetail, 'isPublished'>,
  propertyStatus: PropertyStatus | null,
): 'hidden' | 'public' | 'property-hidden' | 'unknown' {
  if (!room.isPublished) return 'hidden';
  if (propertyStatus === null) return 'unknown';
  return propertyStatus === 'Published' ? 'public' : 'property-hidden';
}

export const roomVisibilityLabels: Record<
  ReturnType<typeof roomVisibility>,
  string
> = {
  hidden: 'Đang ẩn',
  public: 'Đang công khai',
  'property-hidden': 'Đã bật công khai, nhưng tài sản đang ẩn',
  unknown: 'Đã bật công khai, chưa rõ trạng thái tài sản',
};

export const roomStatusLabels: Record<RoomStatus, string> = {
  Available: 'Còn trống',
  Reserved: 'Đã giữ chỗ',
  Occupied: 'Đang thuê',
  Maintenance: 'Đang bảo trì',
};
