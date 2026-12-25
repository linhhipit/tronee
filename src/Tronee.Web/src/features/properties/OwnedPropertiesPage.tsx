import { useEffect, useState } from 'react';
import { Link } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import {
  listOwnedProperties,
  propertyLoadErrorMessage,
  propertyStatusLabels,
} from './propertyApi';
import type { OwnedPropertySummary } from './propertyTypes';
import { PropertyAccess } from './PropertyAccess';
import './properties.css';

const pageSize = 25;

type ListState =
  | { readonly kind: 'ready'; readonly items: readonly OwnedPropertySummary[] }
  | { readonly kind: 'error'; readonly error: unknown };

function OwnedProperties({ request }: { readonly request: AccountRequest }) {
  const [offset, setOffset] = useState(0);
  const [reloadTick, setReloadTick] = useState(0);
  const [loaded, setLoaded] = useState<{
    readonly key: string;
    readonly result: ListState;
  } | null>(null);

  const requestKey = `${offset}:${reloadTick}`;

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    const key = requestKey;
    listOwnedProperties(request, offset, signal).then(
      (items) => {
        if (!signal.aborted) {
          setLoaded({ key, result: { kind: 'ready', items } });
        }
      },
      (error: unknown) => {
        if (signal.aborted) return;
        setLoaded({ key, result: { kind: 'error', error } });
      },
    );
    return () => controller.abort();
  }, [offset, request, requestKey]);

  const current = loaded?.key === requestKey ? loaded.result : null;

  return (
    <section className="prop-page" aria-labelledby="owned-props-heading">
      <header className="prop-header">
        <h1 id="owned-props-heading">Hồ sơ và tài sản của tôi</h1>
        <p className="prop-muted">
          Theo dõi trạng thái xét duyệt hồ sơ chủ trọ, quản lý ảnh, phòng và
          công khai tin đăng.
        </p>
        <div className="prop-actions">
          {current?.kind === 'ready' && current.items.length > 0 && (
            <Link className="btn-primary prop-link-btn" to="/tai-san/nop-ho-so">
              Nộp hồ sơ tài sản mới
            </Link>
          )}
          <Link to="/kyc">Xác minh danh tính</Link>
        </div>
      </header>

      {!current && <p role="status">Đang tải danh sách tài sản…</p>}

      {current?.kind === 'error' && (
        <div className="prop-card">
          <p role="alert">{propertyLoadErrorMessage(current.error)}</p>
          <button
            type="button"
            className="btn-secondary"
            onClick={() => setReloadTick((value) => value + 1)}
          >
            Thử lại
          </button>
        </div>
      )}

      {current?.kind === 'ready' &&
        current.items.length === 0 &&
        offset === 0 && (
          <div className="prop-card" role="status">
            <h2>Chưa có hồ sơ tài sản nào</h2>
            <p className="prop-muted">
              Xác minh danh tính trước, sau đó nộp hồ sơ tài sản đầu tiên để trở
              thành Chủ trọ.
            </p>
            <div className="prop-actions">
              <Link
                className="btn-primary prop-link-btn"
                to="/tai-san/nop-ho-so"
              >
                Nộp hồ sơ đầu tiên
              </Link>
            </div>
          </div>
        )}

      {current?.kind === 'ready' &&
        current.items.length === 0 &&
        offset > 0 && (
          <div className="prop-card">
            <p role="status">Không còn hồ sơ nào ở trang này.</p>
            <div className="prop-actions">
              <button
                type="button"
                className="btn-secondary"
                onClick={() =>
                  setOffset((value) => Math.max(0, value - pageSize))
                }
              >
                Trang trước
              </button>
            </div>
          </div>
        )}

      {current?.kind === 'ready' && current.items.length > 0 && (
        <div className="prop-card">
          <ul className="prop-list">
            {current.items.map((item) => (
              <li key={item.id} className="prop-list-item">
                <div className="prop-list-head">
                  <strong>{item.name}</strong>
                  <span className="prop-chip">
                    {propertyStatusLabels[item.status]}
                  </span>
                </div>
                <div className="prop-actions">
                  <Link to={`/tai-san/${item.id}`}>Mở chi tiết hồ sơ</Link>
                  {item.status === 'Rejected' && (
                    <Link to={`/tai-san/${item.id}/nop-lai`}>
                      Sửa và nộp lại
                    </Link>
                  )}
                  {item.status === 'Published' && (
                    <Link to={`/tin-dang/${item.id}`}>Xem trang công khai</Link>
                  )}
                </div>
              </li>
            ))}
          </ul>

          <div className="prop-actions">
            <button
              type="button"
              className="btn-secondary"
              disabled={offset === 0}
              onClick={() =>
                setOffset((value) => Math.max(0, value - pageSize))
              }
            >
              Trang trước
            </button>
            <button
              type="button"
              className="btn-secondary"
              disabled={current.items.length < pageSize}
              onClick={() => setOffset((value) => value + pageSize)}
            >
              Trang sau
            </button>
          </div>
        </div>
      )}
    </section>
  );
}

export function OwnedPropertiesPage() {
  return (
    <PropertyAccess title="Hồ sơ và tài sản của tôi">
      {(_account, request) => <OwnedProperties request={request} />}
    </PropertyAccess>
  );
}
