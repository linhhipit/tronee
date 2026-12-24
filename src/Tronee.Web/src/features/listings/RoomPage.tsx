import { useCallback } from 'react';
import { Link, useParams } from 'react-router';
import { ListingGallery } from './ListingImages';
import { ListingLoader } from './ListingLoader';
import {
  formatArea,
  formatVnd,
  roomRentText,
  roomStatusLabels,
} from './listingText';
import {
  getProperty,
  getRoom,
  ListingError,
  type PropertyListing,
  type RoomListing,
} from './listingsApi';
import { NoRentalYet } from './PropertyPage';

type RoomWithProperty = {
  readonly room: RoomListing;
  // Null when only the property could not be loaded.
  readonly property: PropertyListing | null;
};

async function loadRoom(
  propertyId: string,
  roomId: string,
  signal: AbortSignal,
): Promise<RoomWithProperty> {
  const [room, property] = await Promise.all([
    getRoom(propertyId, roomId, signal),
    getProperty(propertyId, signal).catch((error: unknown) => {
      // A hidden property hides its rooms, also one that was just read.
      if (error instanceof ListingError && error.kind === 'not-found')
        throw error;
      return null;
    }),
  ]);
  return { room, property };
}

function Room({
  propertyPath,
  data: { room, property },
  reload,
}: {
  propertyPath: string;
  data: RoomWithProperty;
  reload: () => void;
}) {
  return (
    <article className="listing">
      <header>
        <h1>Phòng {room.roomNumber}</h1>
        <p className="listing-rent so-tien">{roomRentText(room)}</p>
        {room.pricingMode === 'ByOccupancy' && (
          <p className="listing-muted">Giá tùy số người ở</p>
        )}
        <p>{roomStatusLabels[room.status]}</p>
        {property ? (
          <p>{property.address}</p>
        ) : (
          <>
            <p role="alert">Chưa tải được địa chỉ và nội quy.</p>
            <button type="button" onClick={reload}>
              Tải lại
            </button>
          </>
        )}
        <Link to={propertyPath}>{property?.name ?? 'Xem tài sản'}</Link>
      </header>
      <ListingGallery images={room.images} name={`Phòng ${room.roomNumber}`} />
      <NoRentalYet />
      <section>
        <h2>Thông tin phòng</h2>
        <dl className="listing-facts">
          <div>
            <dt>Diện tích</dt>
            <dd>{formatArea(room.areaM2)}</dd>
          </div>
          <div>
            <dt>Tầng</dt>
            <dd>{room.floor}</dd>
          </div>
          <div>
            <dt>Số người tối đa</dt>
            <dd>{room.maxOccupants}</dd>
          </div>
        </dl>
      </section>
      {room.pricingMode === 'ByOccupancy' && room.priceTiers.length > 0 && (
        <section>
          <h2>Giá theo số người ở</h2>
          <table className="listing-tiers">
            <thead>
              <tr>
                <th scope="col">Số người</th>
                <th scope="col">Giá mỗi tháng</th>
              </tr>
            </thead>
            <tbody>
              {room.priceTiers.map((tier) => (
                <tr key={tier.occupantCount}>
                  <th scope="row">{tier.occupantCount} người</th>
                  <td className="num">{formatVnd(tier.monthlyRent)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </section>
      )}
      {property?.rulesText && (
        <section>
          <h2>Nội quy</h2>
          <p className="listing-prose">{property.rulesText}</p>
        </section>
      )}
    </article>
  );
}

export function RoomPage() {
  const { propertyId = '', roomId = '' } = useParams();
  const load = useCallback(
    (signal: AbortSignal) => loadRoom(propertyId, roomId, signal),
    [propertyId, roomId],
  );
  const propertyPath = `/tin-dang/${encodeURIComponent(propertyId)}`;
  return (
    <ListingLoader
      load={load}
      subject="Phòng"
      missingLink={<Link to={propertyPath}>Xem tài sản</Link>}
    >
      {(data, reload) => (
        <Room
          key={data.room.id}
          propertyPath={propertyPath}
          data={data}
          reload={reload}
        />
      )}
    </ListingLoader>
  );
}
