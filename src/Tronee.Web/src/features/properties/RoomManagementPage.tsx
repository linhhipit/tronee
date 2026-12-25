import { useEffect, useRef, useState, type FormEvent } from 'react';
import { Link, useNavigate, useParams } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import { IdentityError } from '../identity/identityApi';
import {
  formatMoneyVnd,
  getOwnedProperty,
  isMediaAlreadyAttached,
  isPublicationUnsettled,
  isUnknownOutcome,
  propertyErrorMessage,
  propertyLoadErrorMessage,
  publicationRequirementHint,
  uploadListingMedia,
} from './propertyApi';
import {
  createRoom,
  deleteRoomMedia,
  getOwnedRoom,
  listRoomMedia,
  registerRoomMedia,
  roomStatusLabels,
  roomVisibility,
  roomVisibilityLabels,
  saveRoomPricing,
  selectRoomCover,
  setRoomPublication,
  updateRoomDraft,
} from './roomApi';
import type {
  ListingGallery,
  PropertyStatus,
  RoomDetail,
  RoomPriceTier,
  RoomPricingMode,
} from './propertyTypes';
import { PropertyAccess } from './PropertyAccess';
import './properties.css';

type RoomLoad =
  | {
      readonly kind: 'ready';
      readonly room: RoomDetail;
      readonly gallery: ListingGallery;
      // Null when it could not be read.
      readonly propertyStatus: PropertyStatus | null;
    }
  | { readonly kind: 'error'; readonly error: unknown };

type DraftErrors = Partial<
  Record<'roomNumber' | 'floor' | 'areaM2' | 'maxOccupants' | 'pricing', string>
>;

// The fields drawn at once. The API has no limit on the number of people.
const tierRowsStep = 100;

function buildTierDraft(
  existing: readonly RoomPriceTier[],
): Record<number, string> {
  return Object.fromEntries(
    existing.map((tier) => [tier.occupantCount, String(tier.monthlyRent)]),
  );
}

function TierRows({
  count,
  label,
  values,
  onChange,
}: {
  readonly count: number;
  readonly label: string;
  readonly values: Readonly<Record<number, string>>;
  readonly onChange: (occupants: number, value: string) => void;
}) {
  const [limit, setLimit] = useState(tierRowsStep);
  const shown = Math.min(count, limit);
  return (
    <>
      {Array.from({ length: shown }, (_, idx) => idx + 1).map((occupants) => (
        <div key={occupants} className="prop-tier-row">
          <span>{occupants} người</span>
          <input
            aria-label={`${label} ${occupants} người`}
            type="number"
            min={1}
            value={values[occupants] ?? ''}
            onChange={(event) => onChange(occupants, event.target.value)}
          />
        </div>
      ))}
      {shown < count && (
        <>
          <p className="prop-hint">
            Đang hiện {shown} trên {count} bậc giá. Các bậc chưa hiện vẫn được
            giữ và gửi khi lưu.
          </p>
          <button
            type="button"
            className="btn-secondary"
            onClick={() => setLimit((value) => value + tierRowsStep)}
          >
            Hiện thêm bậc giá
          </button>
        </>
      )}
    </>
  );
}

type RoomProps = {
  readonly propertyId?: string;
  readonly roomId?: string;
};

function RoomManagement({
  request,
  propertyId: propPropertyId,
  roomId: propRoomId,
}: RoomProps & { readonly request: AccountRequest }) {
  const navigate = useNavigate();
  const params = useParams();
  const propertyId = propPropertyId ?? params.propertyId ?? params.id ?? '';
  const roomId = propRoomId ?? params.roomId ?? '';
  const isCreateMode = !roomId;

  const [reloadTick, setReloadTick] = useState(0);
  const [loaded, setLoaded] = useState<{
    readonly key: string;
    readonly result: RoomLoad;
  } | null>(null);

  // Room draft fields.
  const [roomNumber, setRoomNumber] = useState('');
  const [floor, setFloor] = useState('1');
  const [areaM2, setAreaM2] = useState('');
  const [maxOccupants, setMaxOccupants] = useState('2');
  const [pricingMode, setPricingMode] = useState<RoomPricingMode>('Fixed');
  const [monthlyRent, setMonthlyRent] = useState('');
  const [tierInputs, setTierInputs] = useState<Record<number, string>>({});
  const [draftErrors, setDraftErrors] = useState<DraftErrors>({});

  // Action states.
  const [draftBusy, setDraftBusy] = useState(false);
  const [draftError, setDraftError] = useState<unknown>(null);
  const [draftNotice, setDraftNotice] = useState<string | null>(null);
  // An earlier request may have created this room although its reply was lost.
  const [createUnclear, setCreateUnclear] = useState(false);

  const [pricingBusy, setPricingBusy] = useState(false);
  const [pricingError, setPricingError] = useState<unknown>(null);
  const [pricingNotice, setPricingNotice] = useState<string | null>(null);

  const [mediaBusy, setMediaBusy] = useState(false);
  const [mediaError, setMediaError] = useState<unknown>(null);
  const [pendingUploadId, setPendingUploadId] = useState<string | null>(null);

  const [pubBusy, setPubBusy] = useState(false);
  const [pubError, setPubError] = useState<unknown>(null);
  const [pubNotice, setPubNotice] = useState<string | null>(null);
  const [statusRetry, setStatusRetry] = useState<'reading' | 'failed' | null>(
    null,
  );
  // A change whose result only a new read of the room can tell.
  const [pubCheck, setPubCheck] = useState<{
    readonly publish: boolean;
    readonly read: boolean;
  } | null>(null);

  const mountedRef = useRef(true);
  const hydratedRoomRef = useRef<string | null>(null);
  const draftInFlightRef = useRef(false);
  const pricingInFlightRef = useRef(false);
  const mediaInFlightRef = useRef(false);
  const pubInFlightRef = useRef(false);
  const uploadAbortRef = useRef<AbortController | null>(null);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      uploadAbortRef.current?.abort();
    };
  }, []);

  const requestKey =
    !isCreateMode && propertyId && roomId ? `${propertyId}:${roomId}` : '';

  useEffect(() => {
    if (!requestKey) return;
    const controller = new AbortController();
    const { signal } = controller;
    const key = requestKey;
    Promise.all([
      getOwnedRoom(request, propertyId, roomId, signal),
      listRoomMedia(request, propertyId, roomId, signal),
      getOwnedProperty(request, propertyId, signal).then(
        ({ property }) => property.status,
        () => null,
      ),
    ]).then(
      ([room, gallery, propertyStatus]) => {
        if (signal.aborted || !mountedRef.current) return;
        if (hydratedRoomRef.current !== room.id) {
          hydratedRoomRef.current = room.id;
          setRoomNumber(room.roomNumber);
          setFloor(String(room.floor));
          setAreaM2(String(room.areaM2));
          setMaxOccupants(String(room.maxOccupants));
          setPricingMode(room.pricingMode);
          setMonthlyRent(
            room.monthlyRent === null ? '' : String(room.monthlyRent),
          );
          setTierInputs(buildTierDraft(room.priceTiers));
        }
        setLoaded({
          key,
          result: { kind: 'ready', room, gallery, propertyStatus },
        });
        setPubCheck((check) => check && { ...check, read: true });
        setStatusRetry((retry) =>
          retry && propertyStatus === null ? 'failed' : null,
        );
      },
      (error: unknown) => {
        if (signal.aborted || !mountedRef.current) return;
        setLoaded({ key, result: { kind: 'error', error } });
        setStatusRetry(null);
      },
    );
    return () => controller.abort();
  }, [propertyId, reloadTick, request, requestKey, roomId]);

  if (!propertyId) {
    return (
      <section className="prop-page">
        <h1>Quản lý phòng</h1>
        <p role="alert">Thiếu mã tài sản.</p>
        <Link to="/tai-san">Về danh sách tài sản</Link>
      </section>
    );
  }

  const current =
    !isCreateMode && loaded?.key === requestKey ? loaded.result : null;

  if (!isCreateMode && !current) {
    return (
      <section className="prop-page">
        <h1>Quản lý phòng</h1>
        <p role="status">Đang tải thông tin phòng…</p>
      </section>
    );
  }

  if (!isCreateMode && current?.kind === 'error') {
    return (
      <section className="prop-page">
        <h1>Quản lý phòng</h1>
        {pubCheck && !pubCheck.read && (
          <p role="alert">
            Chưa rõ yêu cầu {pubCheck.publish ? 'công khai' : 'gỡ công khai'} đã
            được ghi nhận hay chưa. Tải lại phòng để xem trạng thái.
          </p>
        )}
        <p role="alert">{propertyLoadErrorMessage(current.error)}</p>
        <div className="prop-actions">
          <button
            type="button"
            className="btn-secondary"
            onClick={() => {
              setLoaded(null);
              setReloadTick((value) => value + 1);
            }}
          >
            Thử lại
          </button>
          <Link to={`/tai-san/${propertyId}`}>Về tài sản</Link>
        </div>
      </section>
    );
  }

  const room = current?.kind === 'ready' ? current.room : null;
  const gallery = current?.kind === 'ready' ? current.gallery : null;
  const visibility =
    current?.kind === 'ready'
      ? roomVisibility(current.room, current.propertyStatus)
      : null;
  const publicationText =
    visibility === 'public'
      ? 'công khai'
      : visibility === 'hidden'
        ? 'ẩn'
        : 'bật công khai';
  // The API derives Reserved from an accepted request and still accepts changes to such a room.
  const canEditDraft =
    isCreateMode ||
    (room !== null &&
      !room.isPublished &&
      (room.status === 'Available' || room.status === 'Reserved'));

  function collectPricingPayload(
    maxOcc: number,
    mode: RoomPricingMode,
  ): {
    monthlyRent: number | null;
    priceTiers: readonly RoomPriceTier[];
    error: string | null;
  } {
    if (mode === 'Fixed') {
      if (!monthlyRent.trim()) {
        return { monthlyRent: null, priceTiers: [], error: null };
      }
      const value = Number(monthlyRent);
      if (!Number.isFinite(value) || value <= 0) {
        return {
          monthlyRent: null,
          priceTiers: [],
          error: 'Giá thuê cố định phải là số dương hợp lệ.',
        };
      }
      return { monthlyRent: value, priceTiers: [], error: null };
    }

    const tiers: RoomPriceTier[] = [];
    for (const [key, input] of Object.entries(tierInputs)) {
      const count = Number(key);
      const raw = input.trim();
      // Only this request leaves out the prices above its number of people.
      if (!raw || count > maxOcc) continue;
      const value = Number(raw);
      if (!Number.isFinite(value) || value <= 0) {
        return {
          monthlyRent: null,
          priceTiers: [],
          error: `Giá cho bậc ${count} người phải là số dương hợp lệ.`,
        };
      }
      tiers.push({ occupantCount: count, monthlyRent: value });
    }
    return { monthlyRent: null, priceTiers: tiers, error: null };
  }

  async function handleSaveDraft(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (draftInFlightRef.current) return;
    setDraftError(null);
    setDraftNotice(null);

    const errors: DraftErrors = {};
    if (!roomNumber.trim() || roomNumber.trim().length > 50) {
      errors.roomNumber = 'Hãy nhập số phòng (tối đa 50 ký tự).';
    }
    const floorNum = Number(floor);
    if (!floor.trim() || !Number.isInteger(floorNum)) {
      errors.floor = 'Tầng phải là số nguyên hợp lệ.';
    }
    const areaNum = Number(areaM2);
    if (!/^\d+(?:\.\d{1,2})?$/.test(areaM2.trim()) || areaNum <= 0) {
      errors.areaM2 = 'Diện tích phải là số dương, tối đa 2 chữ số thập phân.';
    }
    const maxNum = Number(maxOccupants);
    if (!maxOccupants.trim() || !Number.isInteger(maxNum) || maxNum <= 0) {
      errors.maxOccupants = 'Số người tối đa phải là số nguyên dương.';
    }

    const pricing = collectPricingPayload(
      Number.isInteger(maxNum) ? maxNum : 1,
      pricingMode,
    );
    if (pricing.error) {
      errors.pricing = pricing.error;
    }

    setDraftErrors(errors);
    if (Object.keys(errors).length > 0) return;

    draftInFlightRef.current = true;
    setDraftBusy(true);
    try {
      const input = {
        roomNumber: roomNumber.trim(),
        floor: floorNum,
        areaM2: areaNum,
        maxOccupants: maxNum,
        pricingMode,
        monthlyRent: pricing.monthlyRent,
        priceTiers: pricing.priceTiers,
      };
      if (isCreateMode) {
        const created = await createRoom(request, propertyId, input);
        if (!mountedRef.current) return;
        void navigate(`/tai-san/${propertyId}/phong/${created.id}`, {
          replace: true,
        });
      } else {
        await updateRoomDraft(request, propertyId, roomId, input);
        if (!mountedRef.current) return;
        setDraftNotice('Đã cập nhật thông tin nháp của phòng.');
        setReloadTick((value) => value + 1);
      }
    } catch (error) {
      if (!mountedRef.current) return;
      if (isCreateMode && isUnknownOutcome(error)) setCreateUnclear(true);
      setDraftError(error);
    } finally {
      draftInFlightRef.current = false;
      if (mountedRef.current) setDraftBusy(false);
    }
  }

  async function handleSavePricing(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!room || pricingInFlightRef.current) return;
    setPricingError(null);
    setPricingNotice(null);

    const pricing = collectPricingPayload(room.maxOccupants, room.pricingMode);
    if (pricing.error) {
      setPricingError(new IdentityError(400, 'room_invalid_price'));
      return;
    }

    pricingInFlightRef.current = true;
    setPricingBusy(true);
    try {
      await saveRoomPricing(request, propertyId, room.id, {
        monthlyRent: pricing.monthlyRent,
        priceTiers: pricing.priceTiers,
      });
      if (!mountedRef.current) return;
      setPricingNotice('Đã lưu giá phòng.');
      setReloadTick((value) => value + 1);
    } catch (error) {
      if (!mountedRef.current) return;
      setPricingError(error);
    } finally {
      pricingInFlightRef.current = false;
      if (mountedRef.current) setPricingBusy(false);
    }
  }

  async function handleUploadRoomImage(file: File | null) {
    if (!room || !file || mediaInFlightRef.current) return;
    mediaInFlightRef.current = true;
    setMediaBusy(true);
    setMediaError(null);
    const controller = new AbortController();
    uploadAbortRef.current = controller;
    try {
      const receipt = await uploadListingMedia(
        request,
        file,
        propertyId,
        room.id,
        controller.signal,
      );
      if (!mountedRef.current) return;
      setPendingUploadId(receipt.uploadId);
      await registerRoomMedia(
        request,
        propertyId,
        room.id,
        receipt.uploadId,
        false,
      );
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

  async function handleRetryAttachRoomMedia() {
    if (!room || !pendingUploadId || mediaInFlightRef.current) return;
    mediaInFlightRef.current = true;
    setMediaBusy(true);
    setMediaError(null);
    try {
      await registerRoomMedia(
        request,
        propertyId,
        room.id,
        pendingUploadId,
        false,
      );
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

  async function handleSelectRoomCover(mediaId: string) {
    if (!room || mediaInFlightRef.current) return;
    mediaInFlightRef.current = true;
    setMediaBusy(true);
    setMediaError(null);
    try {
      await selectRoomCover(request, propertyId, room.id, mediaId);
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

  async function handleDeleteRoomMedia(mediaId: string) {
    if (!room || mediaInFlightRef.current) return;
    mediaInFlightRef.current = true;
    setMediaBusy(true);
    setMediaError(null);
    try {
      await deleteRoomMedia(request, propertyId, room.id, mediaId);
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

  async function handleToggleRoomPublication(publish: boolean) {
    if (!room || pubInFlightRef.current) return;
    pubInFlightRef.current = true;
    setPubBusy(true);
    setPubError(null);
    setPubNotice(null);
    setPubCheck(null);
    try {
      const updated = await setRoomPublication(
        request,
        propertyId,
        room.id,
        publish,
      );
      if (!mountedRef.current) return;
      setPubNotice(
        updated.isPublished
          ? 'Phòng đã được công khai.'
          : 'Phòng đã được gỡ công khai (chuyển sang ẩn).',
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

  const tierCount = Math.max(1, Math.trunc(Number(maxOccupants)) || 1);
  const changeTier = (occupants: number, value: string) =>
    setTierInputs((prev) => ({ ...prev, [occupants]: value }));
  const pubHint = publicationRequirementHint(pubError);
  const pubChecking = pubCheck !== null && !pubCheck.read;
  const pubLocked = pubBusy || pubChecking;

  return (
    <section className="prop-page" aria-labelledby="room-mgmt-heading">
      <header className="prop-header">
        <div className="prop-list-head">
          <h1 id="room-mgmt-heading">
            {isCreateMode
              ? 'Tạo phòng mới'
              : `Quản lý phòng ${room?.roomNumber ?? ''}`}
          </h1>
          {room && visibility && (
            <div className="prop-chips">
              <span className="prop-chip">
                {roomVisibilityLabels[visibility]}
              </span>
              <span className="prop-chip">{roomStatusLabels[room.status]}</span>
            </div>
          )}
        </div>
        <div className="prop-actions">
          <Link to={`/tai-san/${propertyId}`}>Về chi tiết tài sản</Link>
          {room && visibility === 'public' && (
            <Link to={`/tin-dang/${propertyId}/phong/${room.id}`}>
              Xem trang phòng công khai
            </Link>
          )}
        </div>
      </header>

      <form
        className="prop-card prop-form"
        noValidate
        onSubmit={(event) => void handleSaveDraft(event)}
      >
        <h2>{isCreateMode ? 'Thông tin phòng nháp' : 'Thông tin phòng'}</h2>
        {!canEditDraft && (
          <p className="prop-muted">
            Chỉ có thể sửa thông tin nháp khi phòng còn trống hoặc đã giữ chỗ,
            và đang ẩn. Bạn vẫn có thể cập nhật giá, ảnh hoặc gỡ công khai bên
            dưới.
          </p>
        )}

        <div className="prop-two-col">
          <label htmlFor="room-number">
            Số phòng
            <input
              id="room-number"
              name="roomNumber"
              type="text"
              maxLength={50}
              disabled={!canEditDraft || draftBusy}
              value={roomNumber}
              aria-invalid={Boolean(draftErrors.roomNumber)}
              aria-describedby={
                draftErrors.roomNumber ? 'err-roomNumber' : undefined
              }
              onChange={(event) => setRoomNumber(event.target.value)}
            />
            {draftErrors.roomNumber && (
              <span id="err-roomNumber" className="prop-field-error">
                {draftErrors.roomNumber}
              </span>
            )}
          </label>

          <label htmlFor="room-floor">
            Tầng
            <input
              id="room-floor"
              name="floor"
              type="number"
              disabled={!canEditDraft || draftBusy}
              value={floor}
              aria-invalid={Boolean(draftErrors.floor)}
              aria-describedby={draftErrors.floor ? 'err-floor' : undefined}
              onChange={(event) => setFloor(event.target.value)}
            />
            {draftErrors.floor && (
              <span id="err-floor" className="prop-field-error">
                {draftErrors.floor}
              </span>
            )}
          </label>
        </div>

        <div className="prop-two-col">
          <label htmlFor="room-area">
            Diện tích (m²)
            <input
              id="room-area"
              name="areaM2"
              type="number"
              step="0.01"
              min="0.01"
              disabled={!canEditDraft || draftBusy}
              value={areaM2}
              aria-invalid={Boolean(draftErrors.areaM2)}
              aria-describedby={draftErrors.areaM2 ? 'err-areaM2' : undefined}
              onChange={(event) => setAreaM2(event.target.value)}
            />
            {draftErrors.areaM2 && (
              <span id="err-areaM2" className="prop-field-error">
                {draftErrors.areaM2}
              </span>
            )}
          </label>

          <label htmlFor="room-max-occ">
            Số người ở tối đa
            <input
              id="room-max-occ"
              name="maxOccupants"
              type="number"
              min={1}
              disabled={!canEditDraft || draftBusy}
              value={maxOccupants}
              aria-invalid={Boolean(draftErrors.maxOccupants)}
              aria-describedby={
                draftErrors.maxOccupants ? 'err-maxOccupants' : undefined
              }
              onChange={(event) => setMaxOccupants(event.target.value)}
            />
            {draftErrors.maxOccupants && (
              <span id="err-maxOccupants" className="prop-field-error">
                {draftErrors.maxOccupants}
              </span>
            )}
          </label>
        </div>

        <label htmlFor="room-pricing-mode">
          Cách tính giá
          <select
            id="room-pricing-mode"
            name="pricingMode"
            disabled={!canEditDraft || draftBusy}
            value={pricingMode}
            onChange={(event) =>
              setPricingMode(event.target.value as RoomPricingMode)
            }
          >
            <option value="Fixed">Giá cố định hàng tháng</option>
            <option value="ByOccupancy">Giá theo số người ở</option>
          </select>
        </label>

        {isCreateMode &&
          (pricingMode === 'Fixed' ? (
            <label htmlFor="draft-rent">
              Giá thuê tháng (VND, có thể nhập sau)
              <input
                id="draft-rent"
                name="monthlyRent"
                type="number"
                min={1}
                value={monthlyRent}
                onChange={(event) => setMonthlyRent(event.target.value)}
              />
            </label>
          ) : (
            <div className="prop-field-group">
              <span className="prop-hint">
                Bậc giá theo số người (VND / tháng, có thể bổ sung sau khi tạo
                nháp):
              </span>
              <TierRows
                count={tierCount}
                label="Giá thuê cho"
                values={tierInputs}
                onChange={changeTier}
              />
            </div>
          ))}

        {draftErrors.pricing && (
          <p role="alert" className="prop-field-error">
            {draftErrors.pricing}
          </p>
        )}
        {draftNotice && <p role="status">{draftNotice}</p>}
        {draftError !== null && !(isCreateMode && createUnclear) && (
          <p role="alert">{propertyErrorMessage(draftError)}</p>
        )}
        {draftError !== null && isCreateMode && createUnclear && (
          <div role="alert">
            <p>
              {isUnknownOutcome(draftError)
                ? 'Chưa rõ phòng đã được tạo hay chưa.'
                : draftError instanceof IdentityError &&
                    draftError.code === 'room_duplicate_number'
                  ? 'Số phòng này đã có, có thể do lần gửi trước đã tạo xong.'
                  : propertyErrorMessage(draftError)}{' '}
              Hãy xem danh sách phòng trước khi tạo lại.
            </p>
            <p>
              <Link to={`/tai-san/${propertyId}`} target="_blank">
                Xem danh sách phòng trong tab mới
              </Link>
            </p>
          </div>
        )}

        {canEditDraft && (
          <div className="prop-actions">
            <button
              type="submit"
              className={isCreateMode ? 'btn-primary' : 'btn-secondary'}
              disabled={draftBusy}
              aria-disabled={draftBusy}
            >
              {draftBusy
                ? 'Đang lưu phòng…'
                : isCreateMode
                  ? 'Tạo phòng nháp'
                  : 'Lưu thông tin nháp'}
            </button>
          </div>
        )}
      </form>

      {room && (
        <>
          <form
            className="prop-card prop-form"
            onSubmit={(event) => void handleSavePricing(event)}
          >
            <h2>Đặt giá phòng</h2>
            {room.pricingMode === 'Fixed' ? (
              <label htmlFor="room-fixed-rent">
                Giá thuê cố định hàng tháng (VND)
                <input
                  id="room-fixed-rent"
                  type="number"
                  min={1}
                  value={monthlyRent}
                  onChange={(event) => setMonthlyRent(event.target.value)}
                />
                {room.monthlyRent !== null && (
                  <span className="prop-hint">
                    Giá đã lưu: {formatMoneyVnd(room.monthlyRent)} / tháng
                  </span>
                )}
              </label>
            ) : (
              <div className="prop-field-group">
                <p className="prop-muted">
                  Nhập đủ bậc giá từ 1 đến {room.maxOccupants} người trước khi
                  công khai phòng.
                </p>
                <TierRows
                  count={room.maxOccupants}
                  label="Bậc giá"
                  values={tierInputs}
                  onChange={changeTier}
                />
              </div>
            )}
            {pricingNotice && <p role="status">{pricingNotice}</p>}
            {pricingError !== null && (
              <p role="alert">{propertyErrorMessage(pricingError)}</p>
            )}
            <div className="prop-actions">
              <button
                type="submit"
                className="btn-secondary"
                disabled={pricingBusy}
                aria-disabled={pricingBusy}
              >
                {pricingBusy ? 'Đang lưu giá…' : 'Lưu giá phòng'}
              </button>
            </div>
          </form>

          <div className="prop-card">
            <h2>Ảnh phòng và ảnh bìa</h2>
            <label htmlFor="room-media-upload">
              Thêm ảnh phòng (JPEG, PNG, WebP tối đa 10 MB)
              <input
                id="room-media-upload"
                type="file"
                accept=".jpg,.jpeg,.png,.webp,image/jpeg,image/png,image/webp"
                disabled={mediaBusy}
                onChange={(event) => {
                  const file = event.currentTarget.files?.[0] ?? null;
                  event.currentTarget.value = '';
                  void handleUploadRoomImage(file);
                }}
              />
            </label>
            {mediaBusy && <p role="status">Đang cập nhật ảnh phòng…</p>}
            {mediaError !== null && (
              <p role="alert">{propertyErrorMessage(mediaError)}</p>
            )}
            {pendingUploadId && (
              <button
                type="button"
                className="btn-secondary"
                disabled={mediaBusy}
                onClick={() => void handleRetryAttachRoomMedia()}
              >
                Thử gắn lại ảnh vừa tải
              </button>
            )}
            {gallery && gallery.items.length > 0 ? (
              <ul className="prop-media-grid">
                {gallery.items.map((item) => (
                  <li key={item.id} className="prop-media-card">
                    {item.url && (
                      <img
                        src={item.url}
                        alt={
                          item.isCover
                            ? `Ảnh bìa phòng ${room.roomNumber}`
                            : `Ảnh phòng ${room.roomNumber}`
                        }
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
                          onClick={() => void handleSelectRoomCover(item.id)}
                        >
                          Đặt làm ảnh bìa
                        </button>
                      )}
                      <button
                        type="button"
                        className="btn-secondary"
                        disabled={mediaBusy}
                        onClick={() => void handleDeleteRoomMedia(item.id)}
                      >
                        Xóa ảnh
                      </button>
                    </div>
                  </li>
                ))}
              </ul>
            ) : (
              <p className="prop-muted">
                Chưa có ảnh phòng nào. Cần ít nhất 1 ảnh bìa để công khai phòng.
              </p>
            )}
          </div>

          <div className="prop-card">
            <h2>Công khai phòng</h2>
            <p className="prop-muted">
              {visibility === 'public'
                ? 'Người tìm phòng đang xem được phòng này.'
                : visibility === 'property-hidden'
                  ? 'Đã bật công khai, nhưng tài sản đang ẩn nên chưa ai ngoài bạn xem được phòng này. Công khai tài sản để phòng hiện ra.'
                  : visibility === 'unknown'
                    ? 'Đã bật công khai. Chưa đọc được trạng thái tài sản nên chưa rõ người tìm phòng có xem được phòng này hay không.'
                    : 'Chưa ai ngoài bạn xem được phòng này. Cần có giá, ảnh bìa và tài sản đã công khai.'}
            </p>
            {visibility === 'unknown' && (
              <>
                {statusRetry === 'failed' && (
                  <p role="alert">
                    Vẫn chưa đọc được trạng thái tài sản. Hãy thử lại sau ít
                    phút.
                  </p>
                )}
                <button
                  type="button"
                  className="btn-secondary"
                  disabled={statusRetry === 'reading'}
                  aria-disabled={statusRetry === 'reading'}
                  onClick={() => {
                    setStatusRetry('reading');
                    setReloadTick((value) => value + 1);
                  }}
                >
                  {statusRetry === 'reading'
                    ? 'Đang đọc trạng thái tài sản…'
                    : 'Đọc lại trạng thái tài sản'}
                </button>
              </>
            )}
            {pubNotice && <p role="status">{pubNotice}</p>}
            {pubChecking && <p role="status">Đang đọc lại trạng thái phòng…</p>}
            {pubCheck?.read &&
              (room.isPublished === pubCheck.publish ? (
                <p role="status">Phòng hiện đang {publicationText}.</p>
              ) : (
                <p role="alert">
                  Yêu cầu {pubCheck.publish ? 'công khai' : 'gỡ công khai'} chưa
                  được ghi nhận. Phòng vẫn đang {publicationText}, bạn có thể
                  thử lại.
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
              {!room.isPublished ? (
                <button
                  type="button"
                  className="btn-primary"
                  disabled={pubLocked}
                  aria-disabled={pubLocked}
                  onClick={() => void handleToggleRoomPublication(true)}
                >
                  {pubBusy ? 'Đang công khai…' : 'Công khai phòng'}
                </button>
              ) : (
                <button
                  type="button"
                  className="btn-secondary"
                  disabled={pubLocked}
                  aria-disabled={pubLocked}
                  onClick={() => void handleToggleRoomPublication(false)}
                >
                  {pubBusy ? 'Đang gỡ công khai…' : 'Gỡ công khai phòng'}
                </button>
              )}
            </div>
          </div>
        </>
      )}
    </section>
  );
}

export function RoomManagementPage(props: RoomProps) {
  return (
    <PropertyAccess title="Quản lý phòng">
      {(_account, request) => <RoomManagement {...props} request={request} />}
    </PropertyAccess>
  );
}
