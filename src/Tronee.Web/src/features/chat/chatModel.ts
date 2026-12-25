import { IdentityError } from '../identity/identityApi.ts';
import type { Conversation, ListingCard, Message } from './chatApi.ts';

type Item = { readonly id: string };

const without = <T extends Item>(items: readonly T[], drop: readonly T[]) => {
  const ids = new Set(drop.map(({ id }) => id));
  return items.filter(({ id }) => !ids.has(id));
};

// The server order wins: a message that was shown early moves to its place.
export const addNewer = <T extends Item>(
  items: readonly T[],
  page: readonly T[],
): readonly T[] =>
  page.length === 0 ? items : [...without(items, page), ...page];

// For an answer that may be late: what is already on screen is as new or newer
// and keeps its place.
export const addMissing = <T extends Item>(
  items: readonly T[],
  late: readonly T[],
): readonly T[] => [...items, ...without(late, items)];

export const addOlder = <T extends Item>(
  items: readonly T[],
  page: readonly T[],
): readonly T[] => [...without(page, items), ...items];

// The first page of the inbox goes on top of the pages that are already open.
export const refreshInbox = (
  items: readonly Conversation[],
  first: readonly Conversation[],
): readonly Conversation[] => [...first, ...without(items, first)];

export type Draft = {
  readonly id: string;
  readonly body: string;
  readonly place: string;
};

// The same text after an unclear result is the same message, so it keeps its id.
export function draftFor(
  last: Draft | null,
  body: string,
  place = '',
  newId: () => string = () => crypto.randomUUID(),
): Draft {
  return last && last.body === body && last.place === place
    ? last
    : { id: newId(), body, place };
}

// This id belongs to other content, so the next attempt needs a new one.
export const spentDraft = (error: unknown) =>
  error instanceof IdentityError && error.code === 'chat_message_id_conflict';

export function placeName({
  propertyName,
  roomNumber,
}: Pick<
  Extract<ListingCard, { available: true }>,
  'propertyName' | 'roomNumber'
>) {
  return roomNumber ? `Phòng ${roomNumber}, ${propertyName}` : propertyName;
}

export const placePath = (propertyId: string, roomId: string | null) =>
  `/tin-dang/${encodeURIComponent(propertyId)}${
    roomId ? `/phong/${encodeURIComponent(roomId)}` : ''
  }`;

export function previewText(last: Conversation['lastMessage']) {
  if (!last) return 'Chưa có tin nhắn.';
  const text = last.preview ?? 'Đã gửi một chỗ thuê.';
  return last.isMine ? `Bạn: ${text}` : text;
}

// The API stops counting at 100.
export const unreadText = (count: number) =>
  count >= 100 ? 'Hơn 99 tin chưa đọc' : `${count} tin chưa đọc`;

const clock = new Intl.DateTimeFormat('vi-VN', {
  hour: '2-digit',
  minute: '2-digit',
  day: '2-digit',
  month: '2-digit',
  year: 'numeric',
});
export const timeText = (value: string) => clock.format(new Date(value));

export function newMessagesText(title: string, arrived: readonly Message[]) {
  const others = arrived.filter(({ isMine }) => !isMine);
  const last = others.at(-1);
  if (!last) return '';
  return others.length === 1
    ? `${title}: ${last.body ?? 'Đã gửi một chỗ thuê.'}`
    : `Có ${others.length} tin nhắn mới từ ${title}.`;
}
