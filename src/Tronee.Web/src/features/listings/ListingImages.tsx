import { useState } from 'react';
import type { ListingImage } from './listingsApi';

export function ListingGallery({
  images,
  name,
}: {
  images: readonly ListingImage[];
  name: string;
}) {
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [failed, setFailed] = useState<ReadonlySet<string>>(new Set());
  const markFailed = (id: string) =>
    setFailed((current) => new Set(current).add(id));
  const loads = (item: ListingImage) => item.url && !failed.has(item.id);
  // Until someone picks an image, the first one that loads is shown.
  const shown =
    images.find((item) => item.id === selectedId) ??
    images.find(loads) ??
    images[0];

  if (!shown) return <p className="listing-no-image">Chưa có ảnh.</p>;
  const position = images.indexOf(shown) + 1;
  return (
    <div className="listing-gallery">
      {shown.url && !failed.has(shown.id) ? (
        <img
          key={shown.id}
          className="listing-photo"
          src={shown.url}
          alt={`${name}, ảnh ${position} trên ${images.length}`}
          onError={() => markFailed(shown.id)}
        />
      ) : (
        <p className="listing-no-image">Không tải được ảnh.</p>
      )}
      {images.length > 1 && (
        <div className="listing-thumbs" role="group" aria-label="Chọn ảnh">
          {images.map((item, index) => (
            <button
              key={item.id}
              type="button"
              aria-pressed={item === shown}
              aria-label={`Xem ảnh ${index + 1}`}
              onClick={() => setSelectedId(item.id)}
            >
              {item.url && !failed.has(item.id) ? (
                <img
                  src={item.url}
                  alt=""
                  loading="lazy"
                  onError={() => markFailed(item.id)}
                />
              ) : (
                index + 1
              )}
            </button>
          ))}
        </div>
      )}
    </div>
  );
}

// The room next to it has a name, so the picture needs no text of its own.
export function RoomCover({ image }: { image: ListingImage | null }) {
  const [failedUrl, setFailedUrl] = useState<string | null>(null);
  if (!image?.url || image.url === failedUrl) return null;
  const { url } = image;
  return (
    <img
      className="listing-photo"
      src={url}
      alt=""
      loading="lazy"
      onError={() => setFailedUrl(url)}
    />
  );
}
