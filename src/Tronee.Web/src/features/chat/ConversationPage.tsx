import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { Link, useLocation, useParams } from 'react-router';
import { formatPageTitle } from '../../shell/pageTitle';
import type { AccountRequest } from '../identity/accountRequest';
import { isTemporary } from '../identity/identityApi';
import { PropertyAccess } from '../properties/PropertyAccess';
import {
  getConversation,
  isMissing,
  markRead,
  readErrorMessage,
  readMessages,
  sendErrorMessage,
  sendMessage,
  type Message,
} from './chatApi';
import { hasFocus, leaveRetry } from './chatFocus';
import {
  addMissing,
  addNewer,
  addOlder,
  draftFor,
  newMessagesText,
  spentDraft,
  timeText,
  type Draft,
} from './chatModel';
import { Composer, PlaceCard } from './ChatParts';
import { startPolling } from './chatPolling';
import '../properties/properties.css';
import './chat.css';

const interval = 10_000;

const showsEnd = (list: HTMLElement) =>
  list.scrollHeight - list.scrollTop - list.clientHeight < 48;

type Thread = {
  readonly title: string;
  readonly messages: readonly Message[];
  readonly olderCursor: string | null;
};

function ThreadView({
  id,
  request,
}: {
  readonly id: string;
  readonly request: AccountRequest;
}) {
  const { pathname } = useLocation();
  const [thread, setThread] = useState<Thread | null>(null);
  const [state, setState] = useState<'ok' | 'failed' | 'missing'>('ok');
  const [readError, setReadError] = useState<unknown>(null);
  const [announcement, setAnnouncement] = useState('');
  const [older, setOlder] = useState<'idle' | 'loading' | 'failed'>('idle');
  const [body, setBody] = useState('');
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const draft = useRef<Draft | null>(null);
  const polling = useRef<ReturnType<typeof startPolling> | null>(null);
  const leaving = useRef<AbortController | null>(null);
  const log = useRef<HTMLDivElement | null>(null);
  const olderButton = useRef<HTMLButtonElement | null>(null);
  const retryButton = useRef<HTMLButtonElement | null>(null);
  const atEnd = useRef(true);
  const reachedEnd = useRef<(() => void) | null>(null);
  // Set while older messages go in above the one that somebody is reading.
  const fromEnd = useRef<number | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    leaving.current = controller;
    let title: string | null = null;
    let latest: string | null = null;
    let seen: string | null = null;
    let marked: string | null = null;

    // Everything after the cursor, or the newest page of a first read.
    async function readNew(signal: AbortSignal) {
      const first = await readMessages(
        request,
        id,
        latest ? { after: latest } : {},
        signal,
      );
      let items = first.items;
      let page = first;
      while (page.hasNewer && page.latestCursor) {
        page = await readMessages(
          request,
          id,
          { after: page.latestCursor },
          signal,
        );
        items = addNewer(items, page.items);
      }
      return {
        items,
        cursor: page.latestCursor,
        olderCursor: first.olderCursor,
      };
    }

    // Only what somebody has in view at the end of the list counts as read.
    async function markSeen() {
      // A larger window can bring the end into view without a scroll event.
      // A smaller one leaves a reader of the end there: new messages scroll to it.
      if (log.current && showsEnd(log.current)) atEnd.current = true;
      const shown = seen;
      if (
        !shown ||
        shown === marked ||
        !atEnd.current ||
        document.visibilityState === 'hidden'
      )
        return;
      try {
        await markRead(request, id, shown);
        marked = shown;
      } catch {
        // The next read tries again: an unread count is not worth an error.
      }
    }
    reachedEnd.current = () => void markSeen();

    const current = startPolling(async (signal) => {
      try {
        const opening = title === null;
        const name =
          title ?? (await getConversation(request, id, signal)).title;
        const { items, cursor, olderCursor } = await readNew(signal);
        if (signal.aborted) return false;
        const fresh = latest === null;
        title = name;
        latest = cursor ?? latest;
        setThread((open) => ({
          title: name,
          messages: addNewer(open?.messages ?? [], items),
          olderCursor: fresh ? olderCursor : (open?.olderCursor ?? null),
        }));
        leaveRetry(retryButton.current);
        setState('ok');
        const waiting = draft.current;
        if (waiting && items.some((item) => item.id === waiting.id)) {
          // The answer to this send is lost or late, but the message did arrive.
          draft.current = null;
          setBody((text) => (text === waiting.body ? '' : text));
          setError(null);
        }
        if (!opening && items.some(({ isMine }) => !isMine))
          setAnnouncement(newMessagesText(name, items));
        seen = items.filter(({ isMine }) => !isMine).at(-1)?.id ?? seen;
        await markSeen();
        return !signal.aborted;
      } catch (problem) {
        if (signal.aborted) return false;
        if (isMissing(problem)) {
          leaveRetry(retryButton.current);
          setThread(null);
          setState('missing');
          return false;
        }
        if (!isTemporary(problem)) {
          // Private messages leave the page. The next read starts from nothing.
          title = null;
          latest = null;
          atEnd.current = true;
          setThread(null);
        }
        setReadError(problem);
        setState('failed');
        throw problem;
      }
    }, interval);
    polling.current = current;
    return () => {
      controller.abort();
      current.stop();
    };
  }, [id, request]);

  const heading =
    state === 'missing'
      ? 'Không tìm thấy cuộc trò chuyện'
      : (thread?.title ?? 'Cuộc trò chuyện');
  useEffect(() => {
    // The tab names the other person only while the page does.
    document.title = formatPageTitle(pathname, heading);
  }, [heading, pathname]);

  const messages = thread?.messages;
  useLayoutEffect(() => {
    const element = log.current;
    if (!element || !messages) return;
    if (fromEnd.current !== null)
      element.scrollTop = element.scrollHeight - fromEnd.current;
    else if (atEnd.current) element.scrollTop = element.scrollHeight;
    fromEnd.current = null;
  }, [messages]);

  function rememberScroll() {
    const element = log.current;
    if (!element) return;
    const wasAtEnd = atEnd.current;
    // Someone who reads the end follows new messages. Others keep their place.
    atEnd.current = showsEnd(element);
    if (atEnd.current && !wasAtEnd) reachedEnd.current?.();
  }

  async function loadOlder(cursor: string) {
    const signal = leaving.current?.signal;
    if (!signal || older === 'loading') return;
    setOlder('loading');
    try {
      const page = await readMessages(request, id, { before: cursor }, signal);
      if (signal.aborted) return;
      const element = log.current;
      if (element) fromEnd.current = element.scrollHeight - element.scrollTop;
      // The button goes away with the last page. The list goes on from there.
      if (!page.olderCursor && hasFocus(olderButton.current)) element?.focus();
      setThread(
        (open) =>
          open && {
            ...open,
            messages: addOlder(open.messages, page.items),
            olderCursor: page.olderCursor,
          },
      );
      setOlder('idle');
    } catch {
      if (!signal.aborted) setOlder('failed');
    }
  }

  async function send() {
    const signal = leaving.current?.signal;
    if (!signal) return;
    const next = draftFor(draft.current, body);
    draft.current = next;
    setSending(true);
    setError(null);
    setAnnouncement('');
    const showSent = (sent: readonly Message[]) => {
      draft.current = null;
      atEnd.current = true;
      setBody('');
      setAnnouncement('Đã gửi tin nhắn.');
      setThread(
        (open) =>
          open && { ...open, messages: addMissing(open.messages, sent) },
      );
      polling.current?.now();
    };
    try {
      const sent = await sendMessage(request, id, {
        id: next.id,
        body: next.body,
      });
      if (signal.aborted) return;
      showSent([sent]);
    } catch (problem) {
      if (signal.aborted) return;
      if (draft.current !== next) {
        // A read already found the message, so only its answer was lost.
        showSent([]);
        return;
      }
      if (spentDraft(problem)) draft.current = null;
      setError(sendErrorMessage(problem));
      // An unclear result shows up in the list when the message did arrive.
      polling.current?.now();
    } finally {
      if (!signal.aborted) setSending(false);
    }
  }

  if (state === 'missing') {
    return (
      <section className="prop-page">
        <h1>{heading}</h1>
        <p role="status">
          Cuộc trò chuyện này không tồn tại hoặc bạn không tham gia.
        </p>
        <Link to="/tin-nhan">Về danh sách tin nhắn</Link>
      </section>
    );
  }
  return (
    <section className="prop-page">
      <div>
        <h1>{heading}</h1>
        <Link to="/tin-nhan">Về danh sách tin nhắn</Link>
      </div>
      {!thread && state === 'ok' && <p role="status">Đang tải tin nhắn…</p>}
      {state === 'failed' && (
        <div role="alert">
          <p>
            {readErrorMessage(
              readError,
              thread
                ? 'Mất kết nối. Tin mới sẽ hiện khi có kết nối lại.'
                : 'Chưa tải được cuộc trò chuyện. Hãy kiểm tra kết nối.',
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
      {thread && (
        <>
          {/* It scrolls, so the keyboard has to reach it. */}
          <div
            ref={log}
            className="chat-log"
            role="region"
            aria-label={`Tin nhắn với ${thread.title}`}
            tabIndex={0}
            onScroll={rememberScroll}
          >
            {older === 'failed' && (
              <p role="alert">Chưa tải được tin cũ. Hãy thử lại.</p>
            )}
            {thread.olderCursor && (
              <button
                ref={olderButton}
                type="button"
                aria-disabled={older === 'loading'}
                onClick={() => void loadOlder(thread.olderCursor!)}
              >
                {older === 'loading' ? 'Đang tải…' : 'Xem tin cũ hơn'}
              </button>
            )}
            {thread.messages.length === 0 && (
              <p>Chưa có tin nhắn. Hãy gửi lời chào đầu tiên.</p>
            )}
            <ol className="chat-messages">
              {thread.messages.map((message) => (
                <li
                  key={message.id}
                  className={message.isMine ? 'chat-mine' : undefined}
                >
                  <p className="chat-muted">
                    <strong>{message.isMine ? 'Bạn' : thread.title}</strong>,{' '}
                    <time dateTime={message.sentAt}>
                      {timeText(message.sentAt)}
                    </time>
                  </p>
                  {message.listing && <PlaceCard card={message.listing} />}
                  {message.body && <p className="chat-body">{message.body}</p>}
                </li>
              ))}
            </ol>
          </div>
          <p role="status" className="chat-announcement">
            {announcement}
          </p>
          <Composer
            label={`Nhắn cho ${thread.title}`}
            body={body}
            sending={sending}
            error={error}
            onChange={setBody}
            onSend={() => void send()}
          />
        </>
      )}
    </section>
  );
}

export function ConversationPage() {
  const { conversationId = '' } = useParams();
  return (
    <PropertyAccess title="Cuộc trò chuyện">
      {(_account, request) => (
        <ThreadView
          key={conversationId}
          id={conversationId}
          request={request}
        />
      )}
    </PropertyAccess>
  );
}
