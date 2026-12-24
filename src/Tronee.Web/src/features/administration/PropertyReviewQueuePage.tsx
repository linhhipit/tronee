import { useEffect, useState } from 'react';
import { Link } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import {
  listReviewQueue,
  reviewErrorMessage,
  reviewPageSize,
  screeningLabels,
  typeLabels,
  type ReviewQueueItem,
} from './propertyReviewApi';
import { ReviewAccess } from './ReviewAccess';
import './administration.css';

const title = 'Duyệt tài sản';

type Result = {
  readonly key: string;
  readonly items?: readonly ReviewQueueItem[];
  readonly error?: unknown;
};

function Queue({ request }: { readonly request: AccountRequest }) {
  const [offset, setOffset] = useState(0);
  const [attempt, setAttempt] = useState(0);
  const [result, setResult] = useState<Result | null>(null);
  const key = `${offset}:${attempt}`;

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    listReviewQueue(request, offset, signal).then(
      (items) => {
        if (!signal.aborted) setResult({ key, items });
      },
      (error: unknown) => {
        if (!signal.aborted) setResult({ key, error });
      },
    );
    return () => controller.abort();
  }, [key, offset, request]);

  const current = result?.key === key ? result : null;
  const items = current?.items;

  return (
    <section className="review-page">
      <header className="review-head">
        <h1>{title}</h1>
        <button type="button" onClick={() => setAttempt((n) => n + 1)}>
          Tải lại hàng chờ
        </button>
      </header>
      <p className="review-note">Hồ sơ nộp trước xếp trước.</p>

      {!current && <p role="status">Đang tải hàng chờ…</p>}
      {current && !items && (
        <p role="alert">{reviewErrorMessage(current.error)}</p>
      )}
      {items?.length === 0 && (
        <p role="status">
          {offset === 0
            ? 'Không có hồ sơ nào đang chờ duyệt.'
            : 'Không còn hồ sơ nào ở trang này.'}
        </p>
      )}
      {items && items.length > 0 && (
        <ul className="review-queue">
          {items.map(({ property, screening, screeningSimulated }) => (
            <li key={property.id}>
              <h2>
                <Link to={`/quan-tri/duyet-tai-san/${property.id}`}>
                  {property.name}
                </Link>
              </h2>
              <p>
                {typeLabels[property.propertyTypeCode] ??
                  property.propertyTypeCode}
                , {property.addressLine}
              </p>
              <p className="review-note">
                {property.submission === 'FirstProperty'
                  ? 'Hồ sơ đăng ký chủ trọ đầu tiên'
                  : 'Tài sản bổ sung'}
                {property.version > 1 && ', đã nộp lại'}
              </p>
              <p>
                <span className="review-chip">
                  {screeningLabels[screening] ?? screening}
                </span>{' '}
                {screeningSimulated && (
                  <span className="review-chip">Mô phỏng</span>
                )}
              </p>
            </li>
          ))}
        </ul>
      )}
      {(offset > 0 || items?.length === reviewPageSize) && (
        <nav className="review-pager" aria-label="Trang hàng chờ">
          <button
            type="button"
            disabled={offset === 0}
            onClick={() => setOffset(offset - reviewPageSize)}
          >
            Trang trước
          </button>
          <button
            type="button"
            disabled={items?.length !== reviewPageSize}
            onClick={() => setOffset(offset + reviewPageSize)}
          >
            Trang sau
          </button>
        </nav>
      )}
    </section>
  );
}

export function PropertyReviewQueuePage({
  mfaPath,
}: {
  readonly mfaPath?: string;
}) {
  return (
    <ReviewAccess title={title} mfaPath={mfaPath}>
      {(account, request) => <Queue key={account.session} request={request} />}
    </ReviewAccess>
  );
}
