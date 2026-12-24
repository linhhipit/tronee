import { useCallback } from 'react';
import { Link, useParams } from 'react-router';
import { ListingGallery, RoomCover } from './ListingImages';
import { ListingLoader } from './ListingLoader';
import {
  formatArea,
  rentText,
  roomRentText,
  roomStatusLabels,
} from './listingText';
import {
  getProperty,
  type PropertyListing,
  type RoomSummary,
} from './listingsApi';

function RoomItem({
  propertyId,
  room,
}: {
  propertyId: string;
  room: RoomSummary;
}) {
  return (
    <li>
      <RoomCover image={room.cover} />
      <h3>Phòng {room.roomNumber}</h3>
      <p className="listing-rent so-tien">{roomRentText(room)}</p>
      {room.pricingMode === 'ByOccupancy' && (
        <p className="listing-muted">Giá tùy số người ở</p>
      )}
      <p>{roomStatusLabels[room.status]}</p>
      <p className="listing-muted">
        {formatArea(room.areaM2)}, tầng {room.floor}, tối đa {room.maxOccupants}{' '}
        người
      </p>
      <Link to={`/tin-dang/${propertyId}/phong/${room.id}`}>
        Xem phòng {room.roomNumber}
      </Link>
    </li>
  );
}

function Property({ property }: { property: PropertyListing }) {
  const whole = property.rentalMode === 'WholeProperty';
  return (
    <article className="listing">
      <header>
        <h1>{property.name}</h1>
        {whole && (
          <p className="listing-rent so-tien">
            {rentText(property.monthlyRent)}
          </p>
        )}
        <p>{property.address}</p>
        <p className="listing-muted">
          {whole ? 'Cho thuê nguyên căn' : 'Cho thuê theo phòng'}
        </p>
      </header>
      <ListingGallery images={property.images} name={property.name} />
      {whole && <NoRentalYet />}
      {!whole && (
        <section>
          <h2>Phòng</h2>
          {property.rooms.length === 0 ? (
            <p>Chưa có phòng nào được đăng công khai.</p>
          ) : (
            <ul className="listing-rooms">
              {property.rooms.map((room) => (
                <RoomItem key={room.id} propertyId={property.id} room={room} />
              ))}
            </ul>
          )}
        </section>
      )}
      <section>
        <h2>Mô tả</h2>
        <p className="listing-prose">{property.description}</p>
      </section>
      {property.rulesText && (
        <section>
          <h2>Nội quy</h2>
          <p className="listing-prose">{property.rulesText}</p>
        </section>
      )}
    </article>
  );
}

export function NoRentalYet() {
  return (
    <p className="listing-note">
      Chưa thể gửi yêu cầu thuê hoặc đặt cọc trên Web.
    </p>
  );
}

export function PropertyPage() {
  const { propertyId = '' } = useParams();
  const load = useCallback(
    (signal: AbortSignal) => getProperty(propertyId, signal),
    [propertyId],
  );
  return (
    <ListingLoader load={load} subject="Tài sản">
      {(property) => <Property key={property.id} property={property} />}
    </ListingLoader>
  );
}
