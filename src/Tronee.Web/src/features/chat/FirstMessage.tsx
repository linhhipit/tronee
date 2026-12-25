import { useEffect, useRef, useState, type ReactNode } from 'react';
import { useNavigate } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import {
  openRentalConversation,
  sendErrorMessage,
  sendMessage,
  type Conversation,
  type Place,
} from './chatApi';
import { draftFor, placePath, spentDraft, type Draft } from './chatModel';
import { Composer } from './ChatParts';
import './chat.css';

// The conversation starts with the first message, so nobody gets an empty one
// from a person who only looked at the form.
export function FirstMessage({
  label,
  request,
  open,
  place,
  autoFocus = false,
  closed = false,
  children,
}: {
  readonly label: string;
  readonly request: AccountRequest;
  readonly open: () => Promise<Conversation>;
  readonly place?: Place;
  readonly autoFocus?: boolean;
  // A closed form keeps its text and the id of a send with an unclear result.
  readonly closed?: boolean;
  readonly children?: ReactNode;
}) {
  const navigate = useNavigate();
  const [body, setBody] = useState('');
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const draft = useRef<Draft | null>(null);
  const mounted = useRef(false);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);

  async function send() {
    const next = draftFor(
      draft.current,
      body,
      place && placePath(place.propertyId, place.roomId),
    );
    draft.current = next;
    setSending(true);
    setError(null);
    try {
      const { id } = await open();
      await sendMessage(request, id, {
        id: next.id,
        body: next.body,
        ...(place && { listing: place }),
      });
      if (mounted.current)
        void navigate(`/tin-nhan/${id}`, { replace: !!place });
    } catch (problem) {
      if (!mounted.current) return;
      if (spentDraft(problem)) draft.current = null;
      setError(sendErrorMessage(problem));
      setSending(false);
    }
  }

  if (closed) return null;
  return (
    <Composer
      label={label}
      body={body}
      sending={sending}
      error={error}
      autoFocus={autoFocus}
      onChange={setBody}
      onSend={() => void send()}
    >
      {!sending && children}
    </Composer>
  );
}

// Writes to the other side of a rental request. It sends no place card, because
// the place may be hidden by now.
export function RentalRequestMessage({
  requestId,
  action,
  name,
  request,
}: {
  readonly requestId: string;
  readonly action: string;
  readonly name: string;
  readonly request: AccountRequest;
}) {
  const [writing, setWriting] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  const closed = useRef(false);
  useEffect(() => {
    if (closed.current && !writing) button.current?.focus();
  }, [writing]);
  return (
    <>
      {!writing && (
        <div className="prop-actions">
          <button
            ref={button}
            type="button"
            className="btn-secondary"
            onClick={() => setWriting(true)}
          >
            {action}
          </button>
        </div>
      )}
      <FirstMessage
        label={`Nhắn cho ${name}`}
        request={request}
        open={() => openRentalConversation(request, requestId)}
        autoFocus
        closed={!writing}
      >
        <button
          type="button"
          className="btn-secondary"
          onClick={() => {
            closed.current = true;
            setWriting(false);
          }}
        >
          Đóng
        </button>
      </FirstMessage>
    </>
  );
}
