import { useEffect, useRef, useState, type FormEvent } from 'react';
import type { AccountRequest } from '../identity/accountRequest';
import {
  isUnknownOutcome,
  propertyErrorMessage,
  propertyLoadErrorMessage,
} from './propertyApi';
import {
  endServicePrice,
  formatDay,
  formatUnitPrice,
  getBillingServiceTypes,
  groupServicePrices,
  isEffectiveOn,
  lastDay,
  listServicePrices,
  parseUnitPrice,
  pricingUnitLabel,
  publishServicePrice,
  vietnamDays,
  type BillingServiceType,
  type PricingUnit,
  type ServicePrice,
} from './servicePriceApi';

type Editor = {
  readonly kind: 'add' | 'change';
  readonly serviceTypeId: string;
  readonly pricingUnit: PricingUnit;
  readonly priceText: string;
};

// What the landlord confirms is exactly what is sent, even past midnight.
type Review =
  | { readonly kind: 'end'; readonly price: ServicePrice; readonly day: string }
  | {
      readonly kind: 'publish';
      readonly price: Omit<ServicePrice, 'effectiveTo'>;
      readonly replaces: ServicePrice | null;
    };

const focusOnMount = (node: HTMLElement | null) => node?.focus();

export function PropertyServicePrices({
  request,
  propertyId,
  catalogFetcher,
}: {
  readonly request: AccountRequest;
  readonly propertyId: string;
  readonly catalogFetcher: typeof fetch;
}) {
  const [attempt, setAttempt] = useState(0);
  const [loaded, setLoaded] = useState<{
    readonly types: readonly BillingServiceType[];
    readonly prices: readonly ServicePrice[];
    readonly now: number;
  } | null>(null);
  const [loadError, setLoadError] = useState<unknown>(null);
  const [editor, setEditor] = useState<Editor | null>(null);
  const [priceInvalid, setPriceInvalid] = useState(false);
  const [review, setReview] = useState<Review | null>(null);
  const [busy, setBusy] = useState(false);
  const [saveError, setSaveError] = useState<unknown>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const inFlight = useRef(false);
  const mounted = useRef(true);
  const heading = useRef<HTMLHeadingElement>(null);

  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    Promise.all([
      getBillingServiceTypes(signal, catalogFetcher),
      listServicePrices(request, propertyId, signal),
    ]).then(
      ([types, prices]) => {
        if (!signal.aborted) setLoaded({ types, prices, now: Date.now() });
      },
      (reason: unknown) => {
        if (!signal.aborted) setLoadError(reason);
      },
    );
    return () => controller.abort();
  }, [attempt, catalogFetcher, propertyId, request]);

  function reload() {
    setLoaded(null);
    setLoadError(null);
    setAttempt((value) => value + 1);
    // The button that was used goes away. The heading stays, above the result.
    heading.current?.focus();
  }

  if (loadError !== null || loaded === null) {
    return (
      <div className="prop-card">
        <h2 tabIndex={-1} ref={heading}>
          Giá dịch vụ
        </h2>
        {notice && <p role="status">{notice}</p>}
        {saveError !== null && <SaveError error={saveError} />}
        {loadError === null ? (
          <p role="status">Đang tải giá dịch vụ…</p>
        ) : (
          <>
            <p role="alert">{propertyLoadErrorMessage(loadError)}</p>
            <button type="button" className="btn-secondary" onClick={reload}>
              Tải lại giá dịch vụ
            </button>
          </>
        )}
      </div>
    );
  }

  const { types, prices, now } = loaded;
  const { today, nextMonth } = vietnamDays(now);
  const groups = groupServicePrices(prices, today);
  const typeOf = (id: string) => types.find((type) => type.id === id);
  const nameOf = (id: string) =>
    typeOf(id)?.name ?? 'Dịch vụ đã ngừng cung cấp';
  const describe = (price: Omit<ServicePrice, 'effectiveTo'>) =>
    `${formatUnitPrice(price.unitPrice)} ${pricingUnitLabel(
      price.pricingUnit,
      typeOf(price.serviceTypeId)?.meterUnit ?? null,
    )}`;
  // A service whose price already covers the next month is changed, not added.
  const addable = types.filter(
    ({ id }) =>
      !prices.some(
        (price) =>
          price.serviceTypeId === id &&
          (isEffectiveOn(price, nextMonth) || price.effectiveFrom > nextMonth),
      ),
  );

  function open(next: Editor | null) {
    setEditor(next);
    setReview(null);
    setPriceInvalid(false);
    setSaveError(null);
    setNotice(null);
  }

  function openAdd() {
    const first = addable[0];
    if (first)
      open({
        kind: 'add',
        serviceTypeId: first.id,
        pricingUnit: first.meterUnit ? 'MeterReading' : 'PerMonth',
        priceText: '',
      });
  }

  function handleReview(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!editor) return;
    const unitPrice = parseUnitPrice(editor.priceText);
    setPriceInvalid(unitPrice === null);
    if (unitPrice === null) return;
    const { serviceTypeId, pricingUnit } = editor;
    setReview({
      kind: 'publish',
      price: {
        serviceTypeId,
        pricingUnit,
        unitPrice,
        effectiveFrom: nextMonth,
      },
      replaces:
        editor.kind === 'change'
          ? (prices.find(
              (price) =>
                price.serviceTypeId === serviceTypeId &&
                isEffectiveOn(price, nextMonth),
            ) ?? null)
          : null,
    });
  }

  async function handleSave(confirmed: Review) {
    if (inFlight.current) return;
    inFlight.current = true;
    setBusy(true);
    setSaveError(null);
    const name = nameOf(confirmed.price.serviceTypeId);
    try {
      if (confirmed.kind === 'end') {
        await endServicePrice(
          request,
          propertyId,
          confirmed.price.serviceTypeId,
          confirmed.day,
        );
      } else {
        await publishServicePrice(
          request,
          propertyId,
          confirmed.price,
          confirmed.replaces !== null,
        );
      }
      if (!mounted.current) return;
      open(null);
      setNotice(
        confirmed.kind === 'end'
          ? `Đã lưu. Ngừng thu ${name} từ ${formatDay(confirmed.day)}.`
          : `Đã lưu giá ${name}, áp dụng từ ${formatDay(confirmed.price.effectiveFrom)}.`,
      );
      reload();
    } catch (error) {
      if (!mounted.current) return;
      setSaveError(error);
      // The table on screen may be out of date, or the change may be stored.
      if (isUnknownOutcome(error) || isStale(error)) {
        setEditor(null);
        setReview(null);
        reload();
      }
    } finally {
      inFlight.current = false;
      if (mounted.current) setBusy(false);
    }
  }

  const editedType = editor ? typeOf(editor.serviceTypeId) : undefined;

  return (
    <div className="prop-card">
      <h2 tabIndex={-1} ref={heading}>
        Giá dịch vụ
      </h2>
      <p className="prop-muted">
        Chỉ thêm dịch vụ bạn thu tiền. Dịch vụ không có giá thì không tính vào
        hóa đơn. Giá mới và việc ngừng thu có hiệu lực từ ngày 1 của tháng sau.
      </p>
      {notice && <p role="status">{notice}</p>}
      {saveError !== null && !review && <SaveError error={saveError} />}

      {groups.length === 0 ? (
        <p>Chưa thu dịch vụ nào.</p>
      ) : (
        <ul className="prop-list">
          {groups.map(({ serviceTypeId, current, upcoming, past }) => {
            const name = nameOf(serviceTypeId);
            const continuing =
              current && isEffectiveOn(current, nextMonth) ? current : null;
            return (
              <li key={serviceTypeId} className="prop-list-item">
                <h3>{name}</h3>
                <dl className="prop-details">
                  <div>
                    <dt>Đang áp dụng</dt>
                    <dd className="so-tien">
                      {current ? describe(current) : 'Chưa thu'}
                    </dd>
                    {current?.effectiveTo && (
                      <dd className="prop-muted">
                        Đến hết {lastDay(current.effectiveTo)}
                      </dd>
                    )}
                  </div>
                  {upcoming.map((price) => (
                    <div key={price.effectiveFrom}>
                      <dt>Sắp áp dụng, từ {formatDay(price.effectiveFrom)}</dt>
                      <dd className="so-tien">{describe(price)}</dd>
                    </div>
                  ))}
                </dl>
                {upcoming.length > 0 && (
                  <p className="prop-muted">
                    Chưa sửa hay rút được giá sắp áp dụng.
                  </p>
                )}
                {past.length > 0 && (
                  <details>
                    <summary>Lịch sử giá {name}</summary>
                    <ul className="prop-list">
                      {past.map((price) => (
                        <li key={price.effectiveFrom} className="so-tien">
                          {describe(price)}, từ {formatDay(price.effectiveFrom)}{' '}
                          đến hết {lastDay(price.effectiveTo!)}
                        </li>
                      ))}
                    </ul>
                  </details>
                )}
                {continuing && !editor && !review && (
                  <div className="prop-actions">
                    {typeOf(serviceTypeId) && (
                      <button
                        type="button"
                        className="btn-secondary"
                        onClick={() =>
                          open({
                            kind: 'change',
                            serviceTypeId,
                            pricingUnit: continuing.pricingUnit,
                            priceText: '',
                          })
                        }
                      >
                        Đổi giá {name}
                      </button>
                    )}
                    <button
                      type="button"
                      className="btn-secondary"
                      onClick={() => {
                        open(null);
                        setReview({
                          kind: 'end',
                          price: continuing,
                          day: nextMonth,
                        });
                      }}
                    >
                      Ngừng thu {name}
                    </button>
                  </div>
                )}
              </li>
            );
          })}
        </ul>
      )}

      {review ? (
        <div
          className="prop-doc-preview"
          role="group"
          aria-labelledby="service-price-review"
        >
          <h3 id="service-price-review" tabIndex={-1} ref={focusOnMount}>
            {review.kind === 'end'
              ? `Xác nhận ngừng thu ${nameOf(review.price.serviceTypeId)}`
              : `Xác nhận giá ${nameOf(review.price.serviceTypeId)}`}
          </h3>
          {review.kind === 'end' ? (
            <p>
              Giá {describe(review.price)} áp dụng đến hết {lastDay(review.day)}
              . Từ {formatDay(review.day)}, dịch vụ này không còn tính vào hóa
              đơn.
              {typeOf(review.price.serviceTypeId) &&
                ' Muốn thu lại, bạn thêm giá mới.'}
            </p>
          ) : (
            <>
              <dl className="prop-details">
                <div>
                  <dt>Dịch vụ</dt>
                  <dd>{nameOf(review.price.serviceTypeId)}</dd>
                </div>
                <div>
                  <dt>Đơn giá và cách tính</dt>
                  <dd className="so-tien">{describe(review.price)}</dd>
                </div>
                <div>
                  <dt>Bắt đầu áp dụng</dt>
                  <dd>{formatDay(review.price.effectiveFrom)}</dd>
                </div>
                {review.replaces && (
                  <div>
                    <dt>
                      Giá cũ, đến hết {lastDay(review.price.effectiveFrom)}
                    </dt>
                    <dd className="so-tien">{describe(review.replaces)}</dd>
                  </div>
                )}
              </dl>
              <p>
                <strong>
                  Sau khi lưu, bạn chưa sửa hay rút được giá này. Hãy kiểm tra
                  kỹ đơn giá.
                </strong>
              </p>
            </>
          )}
          {saveError !== null && <SaveError error={saveError} />}
          <div className="prop-actions">
            <button
              type="button"
              className="btn-primary"
              disabled={busy}
              onClick={() => void handleSave(review)}
            >
              {busy
                ? 'Đang lưu…'
                : review.kind === 'end'
                  ? 'Xác nhận ngừng thu'
                  : 'Lưu giá dịch vụ'}
            </button>
            <button
              type="button"
              className="btn-secondary"
              disabled={busy}
              onClick={() => {
                setReview(null);
                setSaveError(null);
                if (review.kind === 'end') heading.current?.focus();
              }}
            >
              {review.kind === 'end' ? 'Tiếp tục thu' : 'Sửa lại'}
            </button>
          </div>
        </div>
      ) : editor ? (
        <form className="prop-form" onSubmit={handleReview} noValidate>
          <h3 tabIndex={-1} ref={focusOnMount}>
            {editor.kind === 'add'
              ? 'Thêm giá dịch vụ'
              : `Đổi giá ${nameOf(editor.serviceTypeId)}`}
          </h3>
          <div className="prop-two-col">
            {editor.kind === 'add' && (
              <label htmlFor="service-price-type">
                Dịch vụ
                <select
                  id="service-price-type"
                  value={editor.serviceTypeId}
                  onChange={(event) => {
                    const id = event.target.value;
                    setEditor({
                      ...editor,
                      serviceTypeId: id,
                      pricingUnit: typeOf(id)?.meterUnit
                        ? 'MeterReading'
                        : 'PerMonth',
                    });
                  }}
                >
                  {addable.map(({ id, name }) => (
                    <option key={id} value={id}>
                      {name}
                    </option>
                  ))}
                </select>
              </label>
            )}
            <label htmlFor="service-price-unit">
              Cách tính
              <select
                id="service-price-unit"
                value={editor.pricingUnit}
                onChange={(event) =>
                  setEditor({
                    ...editor,
                    pricingUnit: event.target.value as PricingUnit,
                  })
                }
              >
                {editedType?.meterUnit && (
                  <option value="MeterReading">Theo chỉ số đồng hồ</option>
                )}
                <option value="PerMonth">Theo tháng</option>
                <option value="PerPersonPerMonth">Theo người mỗi tháng</option>
              </select>
            </label>
            <label htmlFor="service-price-amount">
              Đơn giá (₫{' '}
              {pricingUnitLabel(
                editor.pricingUnit,
                editedType?.meterUnit ?? null,
              )}
              )
              <input
                id="service-price-amount"
                inputMode="decimal"
                autoComplete="off"
                aria-invalid={priceInvalid}
                aria-describedby={
                  priceInvalid ? 'service-price-amount-error' : undefined
                }
                value={editor.priceText}
                onChange={(event) =>
                  setEditor({ ...editor, priceText: event.target.value })
                }
              />
            </label>
          </div>
          {priceInvalid && (
            <p
              id="service-price-amount-error"
              className="prop-field-error"
              role="alert"
            >
              Nhập đơn giá lớn hơn 0, ví dụ 4.000 hoặc 4.000,50.
            </p>
          )}
          <p>Áp dụng từ {formatDay(nextMonth)}.</p>
          <div className="prop-actions">
            <button type="submit" className="btn-primary">
              Xem lại giá
            </button>
            <button
              type="button"
              className="btn-secondary"
              onClick={() => {
                open(null);
                heading.current?.focus();
              }}
            >
              Hủy
            </button>
          </div>
        </form>
      ) : (
        <>
          {types.length === 0 ? (
            <p role="status">
              Chưa có loại dịch vụ nào để chọn. Hãy liên hệ quản trị viên.
            </p>
          ) : (
            addable.length > 0 && (
              <div className="prop-actions">
                <button
                  type="button"
                  className="btn-secondary"
                  onClick={openAdd}
                >
                  Thêm giá dịch vụ
                </button>
              </div>
            )
          )}
        </>
      )}
    </div>
  );
}

const isStale = (error: unknown) =>
  error instanceof Error &&
  'code' in error &&
  (error.code === 'property_service_price_overlap' ||
    error.code === 'property_service_price_missing');

function SaveError({ error }: { readonly error: unknown }) {
  return (
    <p role="alert">
      {isUnknownOutcome(error)
        ? 'Chưa rõ thay đổi đã được lưu hay chưa. Hãy xem bảng giá hiện tại trước khi thử lại.'
        : propertyErrorMessage(error)}
    </p>
  );
}
