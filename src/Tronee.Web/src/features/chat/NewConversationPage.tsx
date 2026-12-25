import { useCallback } from 'react';
import { Link, useParams } from 'react-router';
import { ListingLoader } from '../listings/ListingLoader';
import { getProperty, getRoom } from '../listings/listingsApi';
import { PropertyAccess } from '../properties/PropertyAccess';
import { openConversation } from './chatApi';
import { placeName, placePath } from './chatModel';
import { FirstMessage } from './FirstMessage';
import '../properties/properties.css';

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
            <section className="prop-page">
              <h1>Nhắn tin cho chủ trọ</h1>
              <p>
                Hỏi về <Link to={placePath(propertyId, roomId)}>{name}</Link>
              </p>
              <FirstMessage
                key={placePath(propertyId, roomId)}
                label="Tin nhắn đầu tiên"
                request={request}
                open={() => openConversation(request, { propertyId, roomId })}
                place={{ propertyId, roomId }}
              />
            </section>
          )}
        </ListingLoader>
      )}
    </PropertyAccess>
  );
}
