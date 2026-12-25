import type { AccountRequest } from '../identity/accountRequest.ts';
import {
  accountResponse,
  IdentityError,
  responseError,
} from '../identity/identityApi.ts';

// The limit of the API. It counts UTF-16 units, as maxLength does.
export const maxBodyLength = 2000;

export type Place = {
  readonly propertyId: string;
  readonly roomId: string | null;
};
export type ListingCard =
  | { readonly available: false }
  | (Place & {
      readonly available: true;
      readonly propertyName: string;
      readonly roomNumber: string | null;
      readonly monthlyRent: number | null;
      readonly rentIsFrom: boolean;
    });
export type Message = {
  readonly id: string;
  readonly body: string | null;
  readonly listing: ListingCard | null;
  readonly isMine: boolean;
  readonly sentAt: string;
};
export type Conversation = {
  readonly id: string;
  readonly title: string;
  readonly lastMessage: {
    readonly preview: string | null;
    readonly hasListing: boolean;
    readonly isMine: boolean;
    readonly sentAt: string;
  } | null;
  readonly unreadCount: number;
  readonly activityAt: string;
};
export type ConversationPage = {
  readonly items: readonly Conversation[];
  readonly nextCursor: string | null;
};
export type MessagePage = {
  readonly items: readonly Message[];
  readonly olderCursor: string | null;
  readonly latestCursor: string | null;
  readonly hasNewer: boolean;
};

type Fields = Record<string, unknown>;

function invalid(): never {
  throw new IdentityError(502, 'response_invalid');
}

function fields(value: unknown): Fields {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
    ? (value as Fields)
    : invalid();
}

function text(value: unknown): string {
  return typeof value === 'string' && value ? value : invalid();
}

function optionalText(value: unknown): string | null {
  return value === null || value === undefined ? null : text(value);
}

// The API sends an empty title when the other person has no display name.
function nameOf(value: unknown): string {
  if (typeof value !== 'string') return invalid();
  return value.trim() ? value : 'Người dùng Tronee';
}

function flag(value: unknown): boolean {
  return typeof value === 'boolean' ? value : invalid();
}

function amount(value: unknown): number {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0
    ? value
    : invalid();
}

function time(value: unknown): string {
  const read = text(value);
  return Number.isFinite(Date.parse(read)) ? read : invalid();
}

function list<T>(value: unknown, read: (item: unknown) => T): T[] {
  return Array.isArray(value) ? value.map(read) : invalid();
}

function readCard(value: unknown): ListingCard {
  const card = fields(value);
  if (!flag(card.available)) return { available: false };
  return {
    available: true,
    propertyId: text(card.propertyId),
    roomId: optionalText(card.roomId),
    propertyName: text(card.propertyName),
    roomNumber: optionalText(card.roomNumber),
    monthlyRent:
      card.monthlyRent === null || card.monthlyRent === undefined
        ? null
        : amount(card.monthlyRent),
    rentIsFrom: flag(card.rentIsFrom),
  };
}

function readMessage(value: unknown): Message {
  const item = fields(value);
  return {
    id: text(item.id),
    body: optionalText(item.body),
    listing: item.listing ? readCard(item.listing) : null,
    isMine: flag(item.isMine),
    sentAt: time(item.sentAt),
  };
}

function readConversation(value: unknown): Conversation {
  const item = fields(value);
  const last = item.lastMessage ? fields(item.lastMessage) : null;
  return {
    id: text(item.id),
    title: nameOf(item.title),
    lastMessage: last && {
      preview: optionalText(last.preview),
      hasListing: flag(last.hasListing),
      isMine: flag(last.isMine),
      sentAt: time(last.sentAt),
    },
    unreadCount: amount(item.unreadCount),
    activityAt: time(item.activityAt),
  };
}

const conversations = '/api/conversations';
const inConversation = (id: string) =>
  `${conversations}/${encodeURIComponent(id)}`;
const write = (body: unknown): RequestInit => ({
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify(body),
});

export async function listConversations(
  request: AccountRequest,
  cursor: string | null,
  signal: AbortSignal,
): Promise<ConversationPage> {
  const query = cursor ? `?${new URLSearchParams({ cursor })}` : '';
  const page = fields(
    await accountResponse(await request(conversations + query, { signal })),
  );
  return {
    items: list(page.items, readConversation),
    nextCursor: optionalText(page.nextCursor),
  };
}

export async function getConversation(
  request: AccountRequest,
  id: string,
  signal: AbortSignal,
): Promise<Conversation> {
  return readConversation(
    await accountResponse(await request(inConversation(id), { signal })),
  );
}

// Opens the conversation with the landlord of a public place, or finds the one
// that these two people already have.
export async function openConversation(
  request: AccountRequest,
  { propertyId, roomId }: Place,
): Promise<Conversation> {
  return readConversation(
    await accountResponse(
      await request(conversations, write({ propertyId, roomId })),
    ),
  );
}

// The two sides of a rental request can write also when its place is hidden.
export async function openRentalConversation(
  request: AccountRequest,
  rentalRequestId: string,
): Promise<Conversation> {
  return readConversation(
    await accountResponse(
      await request(
        `${conversations}/from-rental-request`,
        write({ rentalRequestId }),
      ),
    ),
  );
}

export async function readMessages(
  request: AccountRequest,
  id: string,
  position: { readonly before?: string; readonly after?: string },
  signal: AbortSignal,
): Promise<MessagePage> {
  const query = new URLSearchParams(position).toString();
  const path = `${inConversation(id)}/messages${query ? `?${query}` : ''}`;
  const page = fields(await accountResponse(await request(path, { signal })));
  return {
    items: list(page.items, readMessage),
    olderCursor: optionalText(page.olderCursor),
    latestCursor: optionalText(page.latestCursor),
    hasNewer: flag(page.hasNewer),
  };
}

// The same id with the same content is safe to send again.
export async function sendMessage(
  request: AccountRequest,
  conversationId: string,
  message: {
    readonly id: string;
    readonly body: string;
    readonly listing?: Place;
  },
): Promise<Message> {
  return readMessage(
    await accountResponse(
      await request(
        `${inConversation(conversationId)}/messages`,
        write(message),
      ),
    ),
  );
}

export async function markRead(
  request: AccountRequest,
  conversationId: string,
  messageId: string,
): Promise<void> {
  const response = await request(
    `${inConversation(conversationId)}/read`,
    write({ messageId }),
  );
  if (!response.ok) throw await responseError(response);
}

export function isMissing(error: unknown) {
  return error instanceof IdentityError && error.status === 404;
}

const signInAgain = 'Phiên đăng nhập đã hết hạn. Hãy đăng nhập lại.';

export function readErrorMessage(error: unknown, otherwise: string): string {
  const status = error instanceof IdentityError ? error.status : null;
  if (status === 401) return signInAgain;
  return status === 403 ? 'Bạn không có quyền xem tin nhắn ở đây.' : otherwise;
}

function waitText(seconds: number) {
  if (seconds <= 0) return 'Hãy chờ một lát rồi gửi lại.';
  return seconds < 60
    ? `Hãy chờ ${seconds} giây rồi gửi lại.`
    : `Hãy chờ ${Math.ceil(seconds / 60)} phút rồi gửi lại.`;
}

export function sendErrorMessage(error: unknown): string {
  if (error instanceof IdentityError) {
    switch (error.code) {
      case 'chat_listing_unavailable':
        return 'Chỗ thuê này không còn được công khai nên chưa gửi được tin.';
      case 'chat_own_listing':
        return 'Đây là chỗ cho thuê của bạn nên không thể tự nhắn tin.';
      case 'chat_message_invalid':
        return `Tin nhắn cần có nội dung và không quá ${maxBodyLength} ký tự.`;
      case 'chat_message_characters_invalid':
        return 'Tin nhắn có ký tự ẩn không gửi được. Hãy xóa phần vừa dán rồi gõ lại.';
      case 'chat_message_id_missing':
        return 'Tin chưa được gửi vì thiếu mã tin. Hãy tải lại trang rồi gửi lại.';
      case 'chat_rental_request_not_found':
        return 'Không tìm thấy yêu cầu thuê này nên chưa gửi được tin.';
      case 'chat_conversation_not_found':
        return 'Bạn không còn ở trong cuộc trò chuyện này.';
      case 'chat_message_id_conflict':
        return 'Tin này chưa gửi được. Hãy gửi lại.';
      case 'chat_busy':
        return `Cuộc trò chuyện đang bận nên tin chưa được gửi. ${waitText(error.retryAfter)}`;
      case 'session_check_interrupted':
        return 'Tin chưa được gửi vì phiên đang được kiểm tra lại. Hãy gửi lại.';
    }
    if (error.status === 429)
      return `Bạn gửi quá nhanh. ${waitText(error.retryAfter)}`;
    if (error.status === 401) return signInAgain;
  }
  // The message may have arrived. The same id keeps a second send harmless.
  return 'Chưa rõ tin đã tới chưa. Hãy kiểm tra kết nối rồi gửi lại, tin sẽ không bị lặp.';
}
