import { useEffect, useState, type ReactNode } from 'react';
import { Link, useLocation } from 'react-router';
import { formatPageTitle } from '../../shell/pageTitle';
import { ListingError } from './listingsApi';
import './listings.css';

type Load<T> = (signal: AbortSignal) => Promise<T>;
type Outcome<T> = { readonly data: T } | { readonly error: unknown };

// Loads a public listing and shows the other states. It never looks at the
// session, so guests and people with an ended session see the page too.
export function ListingLoader<T>({
  load,
  subject,
  missingLink,
  children,
}: {
  load: Load<T>;
  subject: 'Phòng' | 'Tài sản';
  missingLink?: ReactNode;
  children: (data: T, reload: () => void) => ReactNode;
}) {
  const { pathname } = useLocation();
  const [attempt, setAttempt] = useState(0);
  const [last, setLast] = useState<{
    readonly load: Load<T>;
    readonly attempt: number;
    readonly outcome: Outcome<T>;
  } | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    const settle = (outcome: Outcome<T>) => {
      if (!controller.signal.aborted) setLast({ load, attempt, outcome });
    };
    load(controller.signal).then(
      (data) => settle({ data }),
      (error: unknown) => settle({ error }),
    );
    return () => controller.abort();
  }, [load, attempt]);

  const outcome =
    last?.load === load && last.attempt === attempt ? last.outcome : null;
  useEffect(() => {
    // The layout names the tab before the listing has loaded.
    const heading = document.querySelector('main h1');
    if (outcome)
      document.title = formatPageTitle(pathname, heading?.textContent);
  }, [outcome, pathname]);

  const reload = () => {
    setAttempt(attempt + 1);
    // The button goes away, so the focus moves to the page.
    document.querySelector<HTMLElement>('main')?.focus();
  };

  if (outcome && 'data' in outcome) return children(outcome.data, reload);
  if (!outcome) {
    return (
      <div className="listing">
        <h1>{subject}</h1>
        <p role="status">Đang tải thông tin…</p>
      </div>
    );
  }
  const kind =
    outcome.error instanceof ListingError ? outcome.error.kind : 'failed';
  if (kind === 'not-found') {
    return (
      <div className="listing">
        <h1>Không tìm thấy {subject.toLowerCase()}</h1>
        <p role="status">
          Tin này không tồn tại hoặc không còn được đăng công khai.
        </p>
        {missingLink}
        <Link to="/">Về trang chủ</Link>
      </div>
    );
  }
  return (
    <div className="listing">
      <h1>{subject}</h1>
      <p role="alert">
        {kind === 'invalid'
          ? 'Chưa đọc được thông tin này. Hãy thử lại sau.'
          : 'Chưa tải được thông tin. Hãy kiểm tra kết nối rồi thử lại.'}
      </p>
      <button type="button" onClick={reload}>
        Thử lại
      </button>
      <Link to="/">Về trang chủ</Link>
    </div>
  );
}
