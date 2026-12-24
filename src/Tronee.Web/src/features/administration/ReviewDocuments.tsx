import { useEffect, useRef, useState } from 'react';
import type { AccountRequest } from '../identity/accountRequest';
import {
  documentLabels,
  formatTime,
  getReviewDocument,
  reviewErrorMessage,
  type ReviewApplication,
} from './propertyReviewApi';

type Preview =
  | { readonly id: string; readonly kind: 'loading' }
  | { readonly id: string; readonly kind: 'error'; readonly error: unknown }
  | {
      readonly id: string;
      readonly kind: 'ready';
      readonly url: string;
      readonly isImage: boolean;
    };

// Private files live in memory only, for as long as the preview is open.
export function ReviewDocuments({
  request,
  propertyId,
  documents,
}: {
  readonly request: AccountRequest;
  readonly propertyId: string;
  readonly documents: ReviewApplication['documents'];
}) {
  const [preview, setPreview] = useState<Preview | null>(null);
  const close = useRef<(() => void) | null>(null);

  useEffect(() => () => close.current?.(), []);

  function open(id: string) {
    close.current?.();
    const controller = new AbortController();
    let url: string | null = null;
    close.current = () => {
      controller.abort();
      if (url) URL.revokeObjectURL(url);
    };
    setPreview({ id, kind: 'loading' });
    getReviewDocument(request, propertyId, id, controller.signal).then(
      (blob) => {
        if (controller.signal.aborted) return;
        url = URL.createObjectURL(blob);
        setPreview({
          id,
          kind: 'ready',
          url,
          isImage: blob.type.startsWith('image/'),
        });
      },
      (error: unknown) => {
        if (!controller.signal.aborted)
          setPreview({ id, kind: 'error', error });
      },
    );
  }

  function hide() {
    close.current?.();
    close.current = null;
    setPreview(null);
  }

  return (
    <ul className="review-documents">
      {documents.map(({ id, documentType, uploadedAt }) => {
        const label = documentLabels[documentType] ?? documentType;
        const shown = preview?.id === id ? preview : null;
        return (
          <li key={id}>
            <div className="review-head">
              <div>
                <strong>{label}</strong>
                <p className="review-note">Tải lên {formatTime(uploadedAt)}</p>
              </div>
              <button
                type="button"
                aria-expanded={shown !== null}
                aria-label={`${shown ? 'Đóng' : 'Xem'} ${label}`}
                onClick={() => (shown ? hide() : open(id))}
              >
                {shown ? 'Đóng giấy tờ' : 'Xem giấy tờ'}
              </button>
            </div>
            {shown?.kind === 'loading' && (
              <p role="status">Đang tải giấy tờ…</p>
            )}
            {shown?.kind === 'error' && (
              <p role="alert">{reviewErrorMessage(shown.error)}</p>
            )}
            {shown?.kind === 'ready' &&
              (shown.isImage ? (
                <img src={shown.url} alt={label} />
              ) : (
                <a href={shown.url} target="_blank" rel="noreferrer">
                  Mở tệp PDF trong tab mới
                </a>
              ))}
          </li>
        );
      })}
    </ul>
  );
}
