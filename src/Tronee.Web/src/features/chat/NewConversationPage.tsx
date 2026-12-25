import { useCallback, useEffect, useRef, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import { ListingLoader } from '../listings/ListingLoader';
import { getProperty, getRoom } from '../listings/listingsApi';
import { PropertyAccess } from '../properties/PropertyAccess';
import {
  openConversation,
  sendErrorMessage,
  sendMessage,
  type Place,
} from './chatApi';
import {
  draftFor,
  placeName,
  placePath,
  spentDraft,
  type Draft,
} from './chatModel';
import { Composer } from './ChatParts';
import '../properties/properties.css';
import './chat.css';

// The conversation starts with the first message, so a landlord never gets an
// empty one from somebody who only looked at this page.
function FirstMessage({
  place,
  name,
  request,
}: {
  readonly place: Place;
  readonly name: string;
  readonly request: AccountRequest;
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
      placePath(place.propertyId, place.roomId),
    );
    draft.current = next;
    setSending(true);
    setError(null);
    try {
      const { id } = await openConversation(request, place);
      await sendMessage(request, id, {
        id: next.id,
        body: next.body,
        listing: place,
      });
      if (mounted.current) void navigate(`/tin-nhan/${id}`, { replace: true });
    } catch (problem) {
      if (!mounted.current) return;
      if (spentDraft(problem)) draft.current = null;
      setError(sendErrorMessage(problem));
      setSending(false);
    }
  }

  return (
    <section className="prop-page">
      <h1>Nhắn tin cho chủ trọ</h1>
      <p>
        Hỏi về{' '}
        <Link to={placePath(place.propertyId, place.roomId)}>{name}</Link>
      </p>
      <Composer
        label="Tin nhắn đầu tiên"
        body={body}
        sending={sending}
        error={error}
        onChange={setBody}
        onSend={() => void send()}
      />
    </section>
  );
}

export function NewConversationPage() {
  const { propertyId = '', roomId = null } = useParams();
  const load = useCallback(
    async (signal: AbortSignal) => {
      const [property, room] = await Promise.all([
        getProperty(propertyId, signal),
        roomId ? getRoom(propertyId, roomId, signal) : null,
      ]);
      return placeName({
        propertyName: property.name,
        roomNumber: room?.roomNumber ?? null,
      });
    },
    [propertyId, roomId],
  );
  return (
    <PropertyAccess title="Nhắn tin cho chủ trọ">
      {(_account, request) => (
        <ListingLoader load={load} subject={roomId ? 'Phòng' : 'Tài sản'}>
          {(name) => (
            <FirstMessage
              key={placePath(propertyId, roomId)}
              place={{ propertyId, roomId }}
              name={name}
              request={request}
            />
          )}
        </ListingLoader>
      )}
    </PropertyAccess>
  );
}
