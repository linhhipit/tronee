import { useEffect, useRef, useState, type FormEvent } from 'react';
import { Link, useParams } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import { useAccountSession } from '../identity/AccountSession';
import type { Account } from '../identity/session';
import {
  capacityLabels,
  deletePropertyMedia,
  documentTypeLabels,
  fetchOwnedDocumentBlob,
  formatMoneyVnd,
  getContractTemplates,
  getOwnedProperty,
  getPropertyTypes,
  getProvinces,
  getRentalPolicy,
  getWardsByProvince,
  isMediaAlreadyAttached,
  isPublicationUnsettled,
  listPropertyMedia,
  propertyErrorMessage,
  propertyLoadErrorMessage,
  propertyStatusLabels,
  publicationRequirementHint,
  registerPropertyMedia,
  saveRentalPolicy,
  saveWholePropertyRent,
  screeningStatusLabels,
  selectPropertyCover,
  setPropertyPublication,
  uploadListingMedia,
} from './propertyApi';
import type {
  ContractTemplateOption,
  DepositMode,
  ListingGallery,
  PropertyApplicationDetail,
  PropertyDocumentType,
  PropertyTypeOption,
  RentalPolicyDetail,
} from './propertyTypes';
import { DepositPreview } from './DepositPreview';
import { PropertyRooms } from './PropertyRooms';
import { PropertyServicePrices } from './PropertyServicePrices';
import { useOwnedRooms } from './useOwnedRooms';
import { PropertyAccess } from './PropertyAccess';
import './properties.css';

type DetailLoad =
  | {
      readonly kind: 'ready';
      readonly application: PropertyApplicationDetail;
      readonly gallery: Part<ListingGallery>;
      readonly policy: Part<RentalPolicyDetail | null>;
      readonly templates: Part<readonly ContractTemplateOption[]>;
      readonly types: Part<readonly PropertyTypeOption[]>;
    }
  | { readonly kind: 'error'; readonly error: unknown };

// One part may fail without hiding the rest. A failed part is never shown as
// an empty one: saving over a policy that did not load would replace it.
type Part<T> = { readonly value: T } | { readonly error: unknown } | null;

const settle = <T,>(work: Promise<T>): Promise<Part<T>> =>
  work.then(
    (value) => ({ value }),
    (error: unknown) => ({ error }),
  );

const valueOf = <T,>(part: Part<T>) =>
  part && 'value' in part ? part.value : null;
const errorOf = <T,>(part: Part<T>): unknown =>
  part && 'error' in part ? part.error : null;

const typeOf = ({
  types,
  application,
}: Extract<DetailLoad, { readonly kind: 'ready' }>) =>
  valueOf(types)?.find(
    ({ code }) => code === application.property.propertyTypeCode,
  );

function formatDateTime(value: string) {
  const parsed = new Date(value);
  if (Number.isNaN(parsed.getTime())) return value;
  return new Intl.DateTimeFormat('vi-VN', {
    dateStyle: 'medium',
    timeStyle: 'short',
    timeZone: 'Asia/Ho_Chi_Minh',
  }).format(parsed);
}

// The names of an area from the public catalogue, null until they are known. The
// catalogue lists only areas in use and may fail: the page does without it.
function useAreaNames(
  provinceCode: string | null,
  wardCode: string | null,
  catalogFetcher: typeof fetch,
) {
  const area = JSON.stringify([provinceCode, wardCode]);
  const [names, setNames] = useState<{
    readonly area: string;
    readonly ward?: string;
    readonly province?: string;
  }>({ area });
  useEffect(() => {
    if (!provinceCode || !wardCode) return;
    const controller = new AbortController();
    const { signal } = controller;
    const read = (
      list: Promise<
        readonly { readonly code: string; readonly name: string }[]
      >,
      code: string,
      part: 'ward' | 'province',
    ) =>
      list.then(
        (items) => {
          const name = items.find((item) => item.code === code)?.name;
          if (signal.aborted || !name) return;
          setNames((prev) => ({
            ...(prev.area === area ? prev : { area }),
            [part]: name,
          }));
        },
        () => {},
      );
    void read(
      getWardsByProvince(provinceCode, signal, catalogFetcher),
      wardCode,
      'ward',
    );
    void read(getProvinces(signal, catalogFetcher), provinceCode, 'province');
    return () => controller.abort();
  }, [area, catalogFetcher, provinceCode, wardCode]);
  // Names of the area before this one are never shown.
  const known = names.area === area ? names : null;
  return { ward: known?.ward ?? null, province: known?.province ?? null };
}

type DetailProps = {
  readonly propertyId?: string;
  readonly catalogFetcher?: typeof fetch;
};

function Detail({
  account,
  request,
  propertyId: propId,
  catalogFetcher = fetch,
}: DetailProps & {
  readonly account: Account;
  readonly request: AccountRequest;
}) {
  const { session } = useAccountSession();
  const params = useParams();
  const propertyId = propId ?? params.propertyId ?? params.id ?? '';

  const [reloadTick, setReloadTick] = useState(0);
  const [loaded, setLoaded] = useState<{
    readonly key: string;
    readonly result: DetailLoad;
  } | null>(null);

  // Document viewer (in-memory blob object URL only, revoked on close/unmount).
  const [docPreview, setDocPreview] = useState<{
    readonly documentId: string;
    readonly label: string;
    readonly url: string;
    readonly contentType: string;
  } | null>(null);
  const [docLoadingId, setDocLoadingId] = useState<string | null>(null);
  const [docError, setDocError] = useState<unknown>(null);

  // Gallery upload & management state.
  const [mediaBusy, setMediaBusy] = useState(false);
  const [mediaError, setMediaError] = useState<unknown>(null);
  const [pendingUploadId, setPendingUploadId] = useState<string | null>(null);

  // Rental policy form state.
  const [minMonths, setMinMonths] = useState('6');
  const [maxMonths, setMaxMonths] = useState('');
  const [paymentDay, setPaymentDay] = useState('5');
  const [contractTemplateId, setContractTemplateId] = useState('');
  const [depositMode, setDepositMode] = useState<DepositMode>('ByRentMonths');
  const [depositMonths, setDepositMonths] = useState('1');
  const [depositAmount, setDepositAmount] = useState('');
  const [rulesText, setRulesText] = useState('');
  const [policyRangeError, setPolicyRangeError] = useState(false);
  const [policyBusy, setPolicyBusy] = useState(false);
  const [policyError, setPolicyError] = useState<unknown>(null);
  const [policySavedNotice, setPolicySavedNotice] = useState<string | null>(
    null,
  );

  // Whole-property rent update state.
  const [wholeRentInput, setWholeRentInput] = useState('');
  const [rentBusy, setRentBusy] = useState(false);
  const [rentError, setRentError] = useState<unknown>(null);
  const [rentNotice, setRentNotice] = useState<string | null>(null);

  // Publication state.
  const [pubBusy, setPubBusy] = useState(false);
  const [pubError, setPubError] = useState<unknown>(null);
  const [pubNotice, setPubNotice] = useState<string | null>(null);
  // A change whose result only a new read of the property can tell.
  const [pubCheck, setPubCheck] = useState<{
    readonly publish: boolean;
    readonly read: boolean;
  } | null>(null);

  const [rightsBusy, setRightsBusy] = useState(false);
  const [rightsError, setRightsError] = useState<unknown>(null);

  const mountedRef = useRef(true);
  const docUrlRef = useRef<string | null>(null);
  const hydratedPolicyRef = useRef<string | null>(null);
  const hydratedRentRef = useRef<string | null>(null);
  const pubInFlightRef = useRef(false);
  const policyInFlightRef = useRef(false);
  const rentInFlightRef = useRef(false);
  const mediaInFlightRef = useRef(false);
  const readsRef = useRef(new AbortController());

  useEffect(() => {
    mountedRef.current = true;
    const reads = new AbortController();
    readsRef.current = reads;
    return () => {
      mountedRef.current = false;
      reads.abort();
      if (docUrlRef.current) {
        URL.revokeObjectURL(docUrlRef.current);
        docUrlRef.current = null;
      }
    };
  }, []);

  const isLandlord = account.workspaces.allowedWorkspaces.includes('landlord');

  useEffect(() => {
    if (!propertyId) return;
    const controller = new AbortController();
    const { signal } = controller;
    const key = propertyId;

    getOwnedProperty(request, propertyId, signal).then(
      async (application) => {
        if (signal.aborted || !mountedRef.current) return;
        const approved =
          application.property.status === 'Hidden' ||
          application.property.status === 'Published';
        const manages = approved && isLandlord;
        const [types, gallery, policy, templates] = await Promise.all([
          settle(getPropertyTypes(signal, catalogFetcher)),
          manages
            ? settle(listPropertyMedia(request, propertyId, signal))
            : null,
          manages ? settle(getRentalPolicy(request, propertyId, signal)) : null,
          manages ? settle(getContractTemplates(signal, catalogFetcher)) : null,
        ]);
        if (signal.aborted || !mountedRef.current) return;
        if (hydratedRentRef.current !== application.property.id) {
          hydratedRentRef.current = application.property.id;
          if (application.property.monthlyRent !== null) {
            setWholeRentInput(String(application.property.monthlyRent));
          }
        }
        const saved = valueOf(policy);
        if (saved && hydratedPolicyRef.current !== application.property.id) {
          hydratedPolicyRef.current = application.property.id;
          setMinMonths(String(saved.minRentalMonths));
          setMaxMonths(
            saved.maxRentalMonths === null ? '' : String(saved.maxRentalMonths),
          );
          setPaymentDay(String(saved.paymentDay));
          setContractTemplateId(saved.contractTemplateId);
          setDepositMode(saved.depositMode);
          setDepositMonths(
            saved.depositMonths === null ? '' : String(saved.depositMonths),
          );
          setDepositAmount(
            saved.depositAmount === null ? '' : String(saved.depositAmount),
          );
          setRulesText(saved.rulesText ?? '');
        }
        setLoaded({
          key,
          result: {
            kind: 'ready',
            application,
            gallery,
            policy,
            templates,
            types,
          },
        });
        setPubCheck((check) => check && { ...check, read: true });
      },
      (error: unknown) => {
        if (signal.aborted || !mountedRef.current) return;
        setLoaded({ key, result: { kind: 'error', error } });
      },
    );

    return () => controller.abort();
  }, [catalogFetcher, isLandlord, propertyId, reloadTick, request]);

  const current = loaded?.key === propertyId ? loaded.result : null;
  const shown = current?.kind === 'ready' ? current.application : null;
  const areaNames = useAreaNames(
    shown?.provinceCode ?? null,
    shown?.property.wardCode ?? null,
    catalogFetcher,
  );
  // The room list and the deposit preview show the same rooms.
  const roomsShown =
    current?.kind === 'ready' &&
    current.policy !== null &&
    typeOf(current)?.rentalMode === 'ByRoom';
  const ownedRooms = useOwnedRooms(
    request,
    roomsShown ? current.application.property.id : null,
  );

  if (!propertyId) {
    return (
      <section className="prop-page">
        <h1>Chi tiết tài sản</h1>
        <p role="alert">Thiếu mã tài sản.</p>
        <Link to="/tai-san">Về danh sách tài sản</Link>
      </section>
    );
  }

  function closeDocPreview() {
    if (docUrlRef.current) {
      URL.revokeObjectURL(docUrlRef.current);
      docUrlRef.current = null;
    }
    setDocPreview(null);
  }

  function retry() {
    setLoaded(null);
    setReloadTick((value) => value + 1);
  }

  async function handleRefreshRights() {
    if (rightsBusy) return;
    setRightsBusy(true);
    setRightsError(null);
    try {
      await session.refreshWorkspaces(account.key);
    } catch (error) {
      if (mountedRef.current) setRightsError(error);
    } finally {
      if (mountedRef.current) setRightsBusy(false);
    }
  }

  async function handleOpenDocument(documentId: string, label: string) {
    if (docLoadingId) return;
    setDocLoadingId(documentId);
    setDocError(null);
    try {
      const { blob, contentType } = await fetchOwnedDocumentBlob(
        request,
        propertyId,
        documentId,
        readsRef.current.signal,
      );
      if (!mountedRef.current) return;
      if (docUrlRef.current) {
        URL.revokeObjectURL(docUrlRef.current);
      }
      const url = URL.createObjectURL(blob);
      docUrlRef.current = url;
      setDocPreview({ documentId, label, url, contentType });
    } catch (error) {
      if (!mountedRef.current) return;
      setDocError(error);
    } finally {
      if (mountedRef.current) setDocLoadingId(null);
    }
  }

  async function handleUploadPropertyImage(file: File | null) {
    if (!file || mediaInFlightRef.current) return;
    mediaInFlightRef.current = true;
    setMediaBusy(true);
    setMediaError(null);
    try {
      const receipt = await uploadListingMedia(
        request,
        file,
        propertyId,
        undefined,
        readsRef.current.signal,
      );
      if (!mountedRef.current) return;
      setPendingUploadId(receipt.uploadId);
      await registerPropertyMedia(request, propertyId, receipt.uploadId, false);
      if (!mountedRef.current) return;
      setPendingUploadId(null);
      setReloadTick((value) => value + 1);
    } catch (error) {
      if (!mountedRef.current) return;
      if (isMediaAlreadyAttached(error)) {
        setPendingUploadId(null);
        setReloadTick((value) => value + 1);
      } else {
        setMediaError(error);
      }
    } finally {
      mediaInFlightRef.current = false;
      if (mountedRef.current) setMediaBusy(false);
    }
  }

  async function handleRetryAttachPendingMedia() {
    if (!pendingUploadId || mediaInFlightRef.current) return;
    mediaInFlightRef.current = true;
    setMediaBusy(true);
    setMediaError(null);
    try {
      await registerPropertyMedia(request, propertyId, pendingUploadId, false);
      if (!mountedRef.current) return;
      setPendingUploadId(null);
      setReloadTick((value) => value + 1);
    } catch (error) {
      if (!mountedRef.current) return;
      if (isMediaAlreadyAttached(error)) {
        setPendingUploadId(null);
        setReloadTick((value) => value + 1);
      } else {
        setMediaError(error);
      }
    } finally {
      mediaInFlightRef.current = false;
      if (mountedRef.current) setMediaBusy(false);
    }
  }

  async function handleSetCover(mediaId: string) {
    if (mediaInFlightRef.current) return;
    mediaInFlightRef.current = true;
    setMediaBusy(true);
    setMediaError(null);
    try {
      await selectPropertyCover(request, propertyId, mediaId);
      if (!mountedRef.current) return;
      setReloadTick((value) => value + 1);
    } catch (error) {
      if (!mountedRef.current) return;
      setMediaError(error);
    } finally {
      mediaInFlightRef.current = false;
      if (mountedRef.current) setMediaBusy(false);
    }
  }

  async function handleDeleteMedia(mediaId: string) {
    if (mediaInFlightRef.current) return;
    mediaInFlightRef.current = true;
    setMediaBusy(true);
    setMediaError(null);
    try {
      await deletePropertyMedia(request, propertyId, mediaId);
      if (!mountedRef.current) return;
      setReloadTick((value) => value + 1);
    } catch (error) {
      if (!mountedRef.current) return;
      setMediaError(error);
    } finally {
      mediaInFlightRef.current = false;
      if (mountedRef.current) setMediaBusy(false);
    }
  }

  async function handleSavePolicy(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (policyInFlightRef.current) return;
    setPolicyError(null);
    setPolicySavedNotice(null);
    setPolicyRangeError(false);
    if (maxMonths.trim() && Number(maxMonths) < Number(minMonths)) {
      setPolicyRangeError(true);
      return;
    }
    policyInFlightRef.current = true;
    setPolicyBusy(true);
    try {
      await saveRentalPolicy(request, propertyId, {
        minRentalMonths: Number(minMonths),
        maxRentalMonths: maxMonths.trim() ? Number(maxMonths) : null,
        paymentDay: Number(paymentDay),
        contractTemplateId: contractTemplateId.trim(),
        rulesText: rulesText.trim() ? rulesText.trim() : null,
        depositMode,
        depositMonths:
          depositMode === 'ByRentMonths' ? Number(depositMonths) : null,
        depositAmount:
          depositMode === 'FixedAmount' ? Number(depositAmount) : null,
      });
      if (!mountedRef.current) return;
      setPolicySavedNotice('Đã lưu chính sách cho thuê.');
      setReloadTick((value) => value + 1);
    } catch (error) {
      if (!mountedRef.current) return;
      setPolicyError(error);
    } finally {
      policyInFlightRef.current = false;
      if (mountedRef.current) setPolicyBusy(false);
    }
  }

  async function handleSaveWholeRent(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (rentInFlightRef.current) return;
    rentInFlightRef.current = true;
    setRentBusy(true);
    setRentError(null);
    setRentNotice(null);
    try {
      await saveWholePropertyRent(request, propertyId, Number(wholeRentInput));
      if (!mountedRef.current) return;
      setRentNotice('Đã cập nhật giá thuê tháng cho nhà nguyên căn.');
      setReloadTick((value) => value + 1);
    } catch (error) {
      if (!mountedRef.current) return;
      setRentError(error);
    } finally {
      rentInFlightRef.current = false;
      if (mountedRef.current) setRentBusy(false);
    }
  }

  async function handleTogglePublication(publish: boolean) {
    if (pubInFlightRef.current) return;
    pubInFlightRef.current = true;
    setPubBusy(true);
    setPubError(null);
    setPubNotice(null);
    setPubCheck(null);
    try {
      const updated = await setPropertyPublication(
        request,
        propertyId,
        publish,
      );
      if (!mountedRef.current) return;
      setPubNotice(
        updated.status === 'Published'
          ? 'Tài sản đã được công khai.'
          : 'Tài sản đã được gỡ công khai (chuyển sang ẩn).',
      );
      setReloadTick((value) => value + 1);
    } catch (error) {
      if (!mountedRef.current) return;
      if (isPublicationUnsettled(error)) {
        setPubCheck({ publish, read: false });
        setReloadTick((value) => value + 1);
      } else {
        setPubError(error);
      }
    } finally {
      pubInFlightRef.current = false;
      if (mountedRef.current) setPubBusy(false);
    }
  }

  if (!current) {
    return (
      <section className="prop-page">
        <h1>Chi tiết tài sản</h1>
        <p role="status">Đang tải chi tiết hồ sơ tài sản…</p>
      </section>
    );
  }

  if (current.kind === 'error') {
    return (
      <section className="prop-page">
        <h1>Chi tiết tài sản</h1>
        {pubCheck && !pubCheck.read && (
          <p role="alert">
            Chưa rõ yêu cầu {pubCheck.publish ? 'công khai' : 'gỡ công khai'} đã
            được ghi nhận hay chưa. Tải lại hồ sơ để xem trạng thái.
          </p>
        )}
        <p role="alert">{propertyLoadErrorMessage(current.error)}</p>
        <div className="prop-actions">
          <button type="button" className="btn-secondary" onClick={retry}>
            Thử lại
          </button>
          <Link to="/tai-san">Về danh sách tài sản</Link>
        </div>
      </section>
    );
  }

  const { application } = current;
  const { property } = application;
  const gallery = valueOf(current.gallery);
  const galleryError = errorOf(current.gallery);
  const policy = valueOf(current.policy);
  const policyLoadError = errorOf(current.policy) ?? errorOf(current.templates);
  const templates = valueOf(current.templates) ?? [];
  const templateListed = templates.some(({ id }) => id === contractTemplateId);
  const typesError = errorOf(current.types);
  const type = typeOf(current);
  const approved =
    property.status === 'Hidden' || property.status === 'Published';
  const canResubmit =
    property.status === 'Rejected' ||
    (property.status === 'Pending' &&
      application.screening === 'RequiresReplacement');
  const published = property.status === 'Published';
  const pubChecking = pubCheck !== null && !pubCheck.read;
  const pubLocked = pubBusy || pubChecking;
  const pubHint = publicationRequirementHint(pubError);

  return (
    <section className="prop-page" aria-labelledby="prop-detail-heading">
      <header className="prop-header">
        <div className="prop-list-head">
          <h1 id="prop-detail-heading">{property.name}</h1>
          <span className="prop-chip">
            {propertyStatusLabels[property.status]}
          </span>
        </div>
        <div className="prop-actions">
          <Link to="/tai-san">Về danh sách tài sản</Link>
          {property.status === 'Published' && (
            <Link to={`/tin-dang/${property.id}`}>Mở trang công khai</Link>
          )}
          {canResubmit && (
            <Link
              className="btn-primary prop-link-btn"
              to={`/tai-san/${property.id}/nop-lai`}
            >
              Sửa và nộp lại hồ sơ
            </Link>
          )}
        </div>
      </header>

      {property.rejectedReason && (
        <div className="prop-sim-banner" role="alert">
          <strong>Lý do từ chối:</strong> {property.rejectedReason}
        </div>
      )}

      <div className="prop-card">
        <h2>Thông tin hồ sơ</h2>
        <dl className="prop-details">
          <div>
            <dt>Loại tài sản</dt>
            <dd>{type?.name ?? 'Chưa đọc được tên loại'}</dd>
          </div>
          <div>
            <dt>Địa chỉ</dt>
            <dd>
              {property.addressLine},{' '}
              {areaNames.ward
                ? [areaNames.ward, areaNames.province]
                    .filter(Boolean)
                    .join(', ')
                : `mã xã, phường ${property.wardCode}`}
            </dd>
          </div>
          <div>
            <dt>Tọa độ</dt>
            <dd className="so-tien">
              {property.latitude}, {property.longitude}
            </dd>
          </div>
          <div>
            <dt>Tư cách người nộp</dt>
            <dd>{capacityLabels[application.applicantCapacity]}</dd>
          </div>
          <div>
            <dt>Kết quả sàng lọc giấy tờ</dt>
            <dd>
              {screeningStatusLabels[application.screening] ??
                application.screening}
              {application.screeningSimulated ? ' (Mô phỏng)' : ''}
            </dd>
          </div>
          {property.monthlyRent !== null && (
            <div>
              <dt>Giá thuê nguyên căn</dt>
              <dd className="so-tien">
                {formatMoneyVnd(property.monthlyRent)}
              </dd>
            </div>
          )}
        </dl>
        {application.screeningSimulated && (
          <p className="prop-sim-banner" role="note">
            <strong>Sàng lọc mô phỏng:</strong>{' '}
            {application.screeningNotice ??
              'Mô phỏng, không phải sàng lọc giấy tờ thật'}
          </p>
        )}
        <p>{property.description}</p>
      </div>

      <div className="prop-card">
        <h2>Giấy tờ đã nộp ({application.documents.length})</h2>
        {docError !== null && (
          <p role="alert">{propertyLoadErrorMessage(docError)}</p>
        )}
        <ul className="prop-list">
          {application.documents.map((doc) => {
            const label =
              documentTypeLabels[doc.documentType as PropertyDocumentType] ??
              doc.documentType;
            return (
              <li key={doc.id} className="prop-list-item">
                <div className="prop-list-head">
                  <strong>{label}</strong>
                  <button
                    type="button"
                    className="btn-secondary"
                    disabled={docLoadingId !== null}
                    onClick={() => void handleOpenDocument(doc.id, label)}
                  >
                    {docLoadingId === doc.id ? 'Đang tải…' : 'Xem giấy tờ'}
                  </button>
                </div>
                <span className="prop-muted">
                  Tải lên lúc {formatDateTime(doc.uploadedAt)}
                </span>
              </li>
            );
          })}
        </ul>
        {docPreview && (
          <div className="prop-doc-preview" aria-label="Xem trước giấy tờ">
            <div className="prop-list-head">
              <strong>{docPreview.label}</strong>
              <button
                type="button"
                className="btn-secondary"
                onClick={closeDocPreview}
              >
                Đóng bản xem
              </button>
            </div>
            {docPreview.contentType.startsWith('image/') ? (
              <img src={docPreview.url} alt={docPreview.label} />
            ) : (
              <p>
                <a
                  href={docPreview.url}
                  target="_blank"
                  rel="noreferrer noopener"
                >
                  Mở tệp PDF trong tab mới
                </a>
              </p>
            )}
          </div>
        )}
      </div>

      {approved && !isLandlord && (
        <div className="prop-card">
          <h2>Hồ sơ đã được duyệt</h2>
          <p>
            Cập nhật quyền Chủ trọ cho phiên này để thêm ảnh, đặt chính sách
            thuê và công khai tài sản.
          </p>
          {rightsError !== null && (
            <p role="alert">{propertyErrorMessage(rightsError)}</p>
          )}
          <div className="prop-actions">
            <button
              type="button"
              className="btn-primary"
              aria-disabled={rightsBusy}
              onClick={() => void handleRefreshRights()}
            >
              {rightsBusy ? 'Đang cập nhật quyền…' : 'Cập nhật quyền Chủ trọ'}
            </button>
          </div>
        </div>
      )}

      {approved && isLandlord && !current.policy && (
        <p role="status">Đang tải phần quản lý tài sản…</p>
      )}

      {approved && isLandlord && current.policy && (
        <>
          {typesError !== null && (
            <div className="prop-card" role="alert">
              <p>
                Chưa đọc được loại tài sản nên phần giá thuê và phòng đang tạm
                ẩn. {propertyLoadErrorMessage(typesError)}
              </p>
              <button type="button" className="btn-secondary" onClick={retry}>
                Tải lại loại tài sản
              </button>
            </div>
          )}
          <div className="prop-card">
            <h2>Công khai tài sản</h2>
            <p className="prop-muted">
              Trạng thái hiện tại: {propertyStatusLabels[property.status]}. Tài
              sản cần có chính sách cho thuê và ảnh bìa (kèm giá thuê nếu là nhà
              nguyên căn) trước khi công khai.
            </p>
            {pubNotice && <p role="status">{pubNotice}</p>}
            {pubChecking && (
              <p role="status">Đang đọc lại trạng thái tài sản…</p>
            )}
            {pubCheck?.read &&
              (published === pubCheck.publish ? (
                <p role="status">
                  Tài sản hiện đang {published ? 'công khai' : 'ẩn'}.
                </p>
              ) : (
                <p role="alert">
                  Yêu cầu {pubCheck.publish ? 'công khai' : 'gỡ công khai'} chưa
                  được ghi nhận. Tài sản vẫn đang{' '}
                  {published ? 'công khai' : 'ẩn'}, bạn có thể thử lại.
                </p>
              ))}
            {pubError !== null && (
              <div className="prop-requirements" role="alert">
                <p>{propertyErrorMessage(pubError)}</p>
                {pubHint && (
                  <ul>
                    <li>{pubHint}</li>
                  </ul>
                )}
              </div>
            )}
            <div className="prop-actions">
              {property.status === 'Hidden' ? (
                <button
                  type="button"
                  className="btn-primary"
                  disabled={pubLocked}
                  aria-disabled={pubLocked}
                  onClick={() => void handleTogglePublication(true)}
                >
                  {pubBusy ? 'Đang công khai…' : 'Công khai tài sản'}
                </button>
              ) : (
                <button
                  type="button"
                  className="btn-secondary"
                  disabled={pubLocked}
                  aria-disabled={pubLocked}
                  onClick={() => void handleTogglePublication(false)}
                >
                  {pubBusy ? 'Đang gỡ công khai…' : 'Gỡ công khai tài sản'}
                </button>
              )}
            </div>
          </div>

          <div className="prop-card">
            <h2>Thư viện ảnh tài sản</h2>
            <label htmlFor="prop-media-upload">
              Thêm ảnh tài sản (JPEG, PNG, WebP tối đa 10 MB)
              <input
                id="prop-media-upload"
                type="file"
                accept=".jpg,.jpeg,.png,.webp,image/jpeg,image/png,image/webp"
                disabled={mediaBusy}
                onChange={(event) => {
                  const file = event.currentTarget.files?.[0] ?? null;
                  event.currentTarget.value = '';
                  void handleUploadPropertyImage(file);
                }}
              />
            </label>
            {mediaBusy && <p role="status">Đang cập nhật thư viện ảnh…</p>}
            {mediaError !== null && (
              <p role="alert">{propertyErrorMessage(mediaError)}</p>
            )}
            {pendingUploadId && (
              <button
                type="button"
                className="btn-secondary"
                disabled={mediaBusy}
                onClick={() => void handleRetryAttachPendingMedia()}
              >
                Thử gắn lại ảnh vừa tải
              </button>
            )}
            {galleryError !== null ? (
              <div role="alert">
                <p>{propertyLoadErrorMessage(galleryError)}</p>
                <button type="button" className="btn-secondary" onClick={retry}>
                  Tải lại thư viện ảnh
                </button>
              </div>
            ) : gallery && gallery.items.length > 0 ? (
              <ul className="prop-media-grid">
                {gallery.items.map((item) => (
                  <li key={item.id} className="prop-media-card">
                    {item.url && (
                      <img
                        src={item.url}
                        alt={item.isCover ? 'Ảnh bìa tài sản' : 'Ảnh tài sản'}
                      />
                    )}
                    <div className="prop-actions">
                      {item.isCover ? (
                        <span className="prop-chip">Ảnh bìa</span>
                      ) : (
                        <button
                          type="button"
                          className="btn-secondary"
                          disabled={mediaBusy}
                          onClick={() => void handleSetCover(item.id)}
                        >
                          Đặt làm ảnh bìa
                        </button>
                      )}
                      <button
                        type="button"
                        className="btn-secondary"
                        disabled={mediaBusy}
                        onClick={() => void handleDeleteMedia(item.id)}
                      >
                        Xóa ảnh
                      </button>
                    </div>
                  </li>
                ))}
              </ul>
            ) : (
              <p className="prop-muted">Chưa có ảnh tài sản nào.</p>
            )}
          </div>

          {policyLoadError !== null ? (
            <div className="prop-card">
              <h2>Chính sách cho thuê</h2>
              <p role="alert">{propertyLoadErrorMessage(policyLoadError)}</p>
              <button type="button" className="btn-secondary" onClick={retry}>
                Tải lại chính sách
              </button>
            </div>
          ) : (
            <form
              className="prop-card prop-form"
              onSubmit={(event) => void handleSavePolicy(event)}
            >
              <h2>Chính sách cho thuê</h2>
              <p className="prop-muted">
                {policy
                  ? 'Đã có chính sách cho thuê. Bạn có thể cập nhật khi cần.'
                  : 'Chưa cấu hình chính sách cho thuê (bắt buộc trước khi công khai).'}
              </p>
              <div className="prop-two-col">
                <label htmlFor="policy-min-months">
                  Thời hạn thuê tối thiểu (tháng)
                  <input
                    id="policy-min-months"
                    type="number"
                    min={1}
                    required
                    value={minMonths}
                    onChange={(event) => setMinMonths(event.target.value)}
                  />
                </label>
                <label htmlFor="policy-max-months">
                  Thời hạn tối đa (tháng, tùy chọn)
                  <input
                    id="policy-max-months"
                    type="number"
                    min={1}
                    value={maxMonths}
                    onChange={(event) => setMaxMonths(event.target.value)}
                  />
                </label>
              </div>
              <div className="prop-two-col">
                <label htmlFor="policy-payment-day">
                  Ngày thanh toán (1 đến 28)
                  <input
                    id="policy-payment-day"
                    type="number"
                    min={1}
                    max={28}
                    required
                    value={paymentDay}
                    onChange={(event) => setPaymentDay(event.target.value)}
                  />
                </label>
                <label htmlFor="policy-template-id">
                  Mẫu hợp đồng
                  <select
                    id="policy-template-id"
                    required
                    value={templateListed ? contractTemplateId : ''}
                    onChange={(event) =>
                      setContractTemplateId(event.target.value)
                    }
                  >
                    <option value="">
                      {contractTemplateId && !templateListed
                        ? 'Mẫu đang dùng đã ngừng, chọn mẫu khác'
                        : 'Chọn mẫu hợp đồng'}
                    </option>
                    {templates.map(({ id, name }) => (
                      <option key={id} value={id}>
                        {name}
                      </option>
                    ))}
                  </select>
                </label>
              </div>
              <div className="prop-two-col">
                <label htmlFor="policy-deposit-mode">
                  Cách tính tiền cọc
                  <select
                    id="policy-deposit-mode"
                    value={depositMode}
                    onChange={(event) =>
                      setDepositMode(event.target.value as DepositMode)
                    }
                  >
                    <option value="ByRentMonths">
                      Theo số tháng tiền thuê
                    </option>
                    <option value="FixedAmount">Số tiền cố định (VND)</option>
                  </select>
                </label>
                {depositMode === 'ByRentMonths' ? (
                  <label htmlFor="policy-deposit-months">
                    Số tháng đặt cọc
                    <input
                      id="policy-deposit-months"
                      aria-describedby="policy-deposit-preview"
                      type="number"
                      min={1}
                      required
                      value={depositMonths}
                      onChange={(event) => setDepositMonths(event.target.value)}
                    />
                  </label>
                ) : (
                  <label htmlFor="policy-deposit-amount">
                    Số tiền cọc cố định (VND)
                    <input
                      id="policy-deposit-amount"
                      aria-describedby="policy-deposit-preview"
                      type="number"
                      min={1}
                      required
                      value={depositAmount}
                      onChange={(event) => setDepositAmount(event.target.value)}
                    />
                  </label>
                )}
              </div>
              {type && (
                <DepositPreview
                  owned={ownedRooms}
                  byRoom={type.rentalMode === 'ByRoom'}
                  wholeRent={property.monthlyRent}
                  mode={depositMode}
                  months={depositMonths}
                  amount={depositAmount}
                />
              )}
              <label htmlFor="policy-rules">
                Nội quy tài sản (tùy chọn)
                <textarea
                  id="policy-rules"
                  value={rulesText}
                  onChange={(event) => setRulesText(event.target.value)}
                />
              </label>
              {templates.length === 0 && (
                <p role="status">
                  Chưa có mẫu hợp đồng nào đang hoạt động, nên chưa lưu được
                  chính sách. Hãy liên hệ quản trị viên.
                </p>
              )}
              {policyRangeError && (
                <p role="alert">
                  Thời hạn tối đa phải bằng hoặc dài hơn thời hạn tối thiểu.
                </p>
              )}
              {policySavedNotice && <p role="status">{policySavedNotice}</p>}
              {policyError !== null && (
                <p role="alert">{propertyErrorMessage(policyError)}</p>
              )}
              <div className="prop-actions">
                <button
                  type="submit"
                  className="btn-secondary"
                  disabled={policyBusy || !templateListed}
                  aria-disabled={policyBusy || !templateListed}
                >
                  {policyBusy
                    ? 'Đang lưu chính sách…'
                    : 'Lưu chính sách cho thuê'}
                </button>
              </div>
            </form>
          )}

          <PropertyServicePrices
            key={property.id}
            request={request}
            propertyId={property.id}
            catalogFetcher={catalogFetcher}
          />

          {type?.rentalMode === 'WholeProperty' && (
            <form
              className="prop-card prop-form"
              onSubmit={(event) => void handleSaveWholeRent(event)}
            >
              <h2>Giá thuê nhà nguyên căn</h2>
              <label htmlFor="whole-rent-amount">
                Giá thuê hàng tháng (VND)
                <input
                  id="whole-rent-amount"
                  type="number"
                  min={1}
                  required
                  value={wholeRentInput}
                  onChange={(event) => setWholeRentInput(event.target.value)}
                />
              </label>
              {rentNotice && <p role="status">{rentNotice}</p>}
              {rentError !== null && (
                <p role="alert">{propertyErrorMessage(rentError)}</p>
              )}
              <button
                type="submit"
                className="btn-secondary"
                disabled={rentBusy}
              >
                {rentBusy ? 'Đang lưu giá…' : 'Lưu giá thuê nguyên căn'}
              </button>
            </form>
          )}
          {type?.rentalMode === 'ByRoom' && (
            <PropertyRooms
              owned={ownedRooms}
              propertyId={property.id}
              propertyStatus={property.status}
            />
          )}
        </>
      )}
    </section>
  );
}

export function PropertyDetailPage(props: DetailProps) {
  return (
    <PropertyAccess title="Chi tiết tài sản">
      {(account, request) => (
        <Detail {...props} account={account} request={request} />
      )}
    </PropertyAccess>
  );
}
