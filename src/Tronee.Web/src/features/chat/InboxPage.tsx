import { useEffect, useRef, useState } from 'react';
import { Link } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import { isTemporary } from '../identity/identityApi';
import { PropertyAccess } from '../properties/PropertyAccess';
import {
  listConversations,
  readErrorMessage,
  type ConversationPage,
} from './chatApi';
import { hasFocus, leaveRetry } from './chatFocus';
import {
  addMissing,
  previewText,
  refreshInbox,
  timeText,
  unreadText,
} from './chatModel';
import { startPolling } from './chatPolling';
import '../properties/properties.css';
import './chat.css';

const interval = 30_000;

function Inbox({ request }: { readonly request: AccountRequest }) {
  const [inbox, setInbox] = useState<ConversationPage | null>(null);
  const [failed, setFailed] = useState(false);
  const [readError, setReadError] = useState<unknown>(null);
  const [more, setMore] = useState<'idle' | 'loading' | 'failed'>('idle');
  const polling = useRef<ReturnType<typeof startPolling> | null>(null);
  const list = useRef<HTMLUListElement | null>(null);
  const moreButton = useRef<HTMLButtonElement | null>(null);
  const retryButton = useRef<HTMLButtonElement | null>(null);
  const leaving = useRef<AbortController | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    leaving.current = controller;
    const current = startPolling(async (signal) => {
      try {
        const first = await listConversations(request, null, signal);
        if (signal.aborted) return false;
        setInbox((open) =>
          open
            ? {
                items: refreshInbox(open.items, first.items),
                nextCursor: open.nextCursor,
              }
            : first,
        );
        leaveRetry(retryButton.current);
        setFailed(false);
        return true;
      } catch (error) {
        if (!signal.aborted) {
          setReadError(error);
          setFailed(true);
          // Private messages leave the page when the server refuses them.
          if (!isTemporary(error)) setInbox(null);
        }
        throw error;
      }
    }, interval);
    polling.current = current;
    return () => {
      controller.abort();
      current.stop();
    };
  }, [request]);

  async function loadMore(cursor: string) {
    const signal = leaving.current?.signal;
    if (!signal || more === 'loading') return;
    setMore('loading');
    try {
      const page = await listConversations(request, cursor, signal);
      if (signal.aborted) return;
      // The button goes away with the last page. From the last conversation
      // above it, the next Tab reaches the first new one.
      if (!page.nextCursor && hasFocus(moreButton.current))
        [...(list.current?.querySelectorAll('a') ?? [])].at(-1)?.focus();
      setInbox(
        (open) =>
          open && {
            items: addMissing(open.items, page.items),
            nextCursor: page.nextCursor,
          },
      );
      setMore('idle');
    } catch {
      if (!signal.aborted) setMore('failed');
    }
  }

  return (
    <section className="prop-page">
      <h1>Tin nhắn</h1>
      {!inbox && !failed && <p role="status">Đang tải tin nhắn…</p>}
      {failed && (
        <div role="alert">
          <p>
            {readErrorMessage(
              readError,
              inbox
                ? 'Chưa cập nhật được tin nhắn mới.'
                : 'Chưa tải được tin nhắn. Hãy kiểm tra kết nối.',
            )}
          </p>
          <button
            ref={retryButton}
            type="button"
            onClick={() => polling.current?.now()}
          >
            Thử lại
          </button>
        </div>
      )}
      {inbox?.items.length === 0 && (
        <p role="status">
          Chưa có cuộc trò chuyện nào. Cuộc trò chuyện giữa người tìm chỗ và chủ
          trọ sẽ hiện ở đây.
        </p>
      )}
      {inbox && inbox.items.length > 0 && (
        <ul ref={list} className="chat-inbox">
          {inbox.items.map(({ id, title, lastMessage, unreadCount }) => (
            <li key={id}>
              <Link to={`/tin-nhan/${id}`}>{title}</Link>
              {unreadCount > 0 && (
                <strong className="prop-chip">{unreadText(unreadCount)}</strong>
              )}
              <p className="chat-preview">{previewText(lastMessage)}</p>
              {lastMessage && (
                <time className="chat-muted" dateTime={lastMessage.sentAt}>
                  {timeText(lastMessage.sentAt)}
                </time>
              )}
            </li>
          ))}
        </ul>
      )}
      {more === 'failed' && (
        <p role="alert">Chưa tải thêm được. Hãy thử lại.</p>
      )}
      {inbox?.nextCursor && (
        <div className="prop-actions">
          <button
            ref={moreButton}
            type="button"
            aria-disabled={more === 'loading'}
            onClick={() => void loadMore(inbox.nextCursor!)}
          >
            {more === 'loading' ? 'Đang tải…' : 'Xem cuộc trò chuyện cũ hơn'}
          </button>
        </div>
      )}
    </section>
  );
}

export function InboxPage() {
  return (
    <PropertyAccess title="Tin nhắn">
      {(_account, request) => <Inbox request={request} />}
    </PropertyAccess>
  );
}
