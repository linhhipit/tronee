import { useEffect, useRef, useState, type FormEvent } from 'react';
import { Link, useNavigate, useParams } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import { IdentityError } from '../identity/identityApi';
import {
  capacityLabels,
  documentTypeLabels,
  getOwnedProperty,
  getPropertyTypes,
  getProvinces,
  getWardsByProvince,
  hasRequiredDocumentsForCapacity,
  isUnknownOutcome,
  propertyErrorMessage,
  propertyLoadErrorMessage,
  resubmitProperty,
  submitProperty,
  uploadPropertyDocument,
} from './propertyApi';
import type {
  ApplicantCapacity,
  PropertyApplicationDetail,
  PropertyDocumentType,
  PropertyTypeOption,
  ProvinceOption,
  WardOption,
} from './propertyTypes';
import { PropertyAccess } from './PropertyAccess';
import './properties.css';

type StagedDocument = {
  readonly uploadId: string;
  readonly documentType: PropertyDocumentType;
  readonly fileName: string;
  readonly size: number;
};

type FieldErrors = Partial<
  Record<
    | 'propertyTypeCode'
    | 'name'
    | 'description'
    | 'provinceCode'
    | 'wardCode'
    | 'addressLine'
    | 'latitude'
    | 'longitude'
    | 'monthlyRent'
    | 'documents',
    string
  >
>;

const allCapacities: readonly ApplicantCapacity[] = [
  'Owner',
  'AuthorizedRepresentative',
  'Sublessor',
];

const documentTypesByCapacity: Record<
  ApplicantCapacity,
  readonly PropertyDocumentType[]
> = {
  Owner: ['OwnershipCertificate', 'OtherOwnershipEvidence'],
  AuthorizedRepresentative: ['OwnershipCertificate', 'RentalAuthorization'],
  Sublessor: ['OriginalLease', 'SubleaseClause', 'SubleaseAuthorization'],
};

const capacityRequirementText: Record<ApplicantCapacity, string> = {
  Owner:
    'Cần ít nhất 1 giấy chứng nhận quyền sở hữu hoặc chứng cứ quyền sở hữu khác.',
  AuthorizedRepresentative:
    'Cần đủ cả Giấy chứng nhận quyền sở hữu và Văn bản ủy quyền cho thuê.',
  Sublessor:
    'Cần Hợp đồng thuê gốc kèm Điều khoản cho thuê lại hoặc Văn bản đồng ý cho thuê lại.',
};

function validCoordinate(
  value: string,
  min: number,
  max: number,
): number | null {
  const trimmed = value.trim();
  if (!trimmed || !/^-?\d+(?:\.\d{1,7})?$/.test(trimmed)) return null;
  const num = Number(trimmed);
  if (!Number.isFinite(num) || num < min || num > max) return null;
  return num;
}

function validPositiveMoney(value: string): number | null {
  const trimmed = value.trim();
  if (!trimmed) return null;
  if (!/^\d+(?:\.\d{1,2})?$/.test(trimmed)) return null;
  const num = Number(trimmed);
  if (!Number.isFinite(num) || num <= 0 || num > 999_999_999_999.99)
    return null;
  return num;
}

type SubmissionProps = {
  readonly mode?: 'create' | 'resubmit';
  readonly resubmitPropertyId?: string;
  readonly catalogFetcher?: typeof fetch;
};

function Submission({
  request,
  mode = 'create',
  resubmitPropertyId,
  catalogFetcher = fetch,
}: SubmissionProps & { readonly request: AccountRequest }) {
  const navigate = useNavigate();
  const params = useParams();
  const targetPropertyId =
    mode === 'resubmit'
      ? (resubmitPropertyId ?? params.propertyId ?? params.id ?? '')
      : '';

  const [catalogState, setCatalogState] = useState<{
    readonly status: 'ready' | 'error';
    readonly types: readonly PropertyTypeOption[];
    readonly provinces: readonly ProvinceOption[];
    readonly error?: unknown;
  } | null>(null);

  const [existingApp, setExistingApp] = useState<{
    readonly key: string;
    readonly data: PropertyApplicationDetail | null;
    readonly error: unknown;
  } | null>(null);

  const [wardsState, setWardsState] = useState<{
    readonly provinceCode: string;
    readonly status: 'ready' | 'error';
    readonly wards: readonly WardOption[];
    readonly error?: unknown;
  } | null>(null);

  const [propertyTypeCode, setPropertyTypeCode] = useState('');
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [provinceInput, setProvinceInput] = useState('');
  const [wardInput, setWardInput] = useState('');
  const [addressLine, setAddressLine] = useState('');
  const [latitude, setLatitude] = useState('');
  const [longitude, setLongitude] = useState('');
  const [monthlyRent, setMonthlyRent] = useState('');
  const [applicantCapacity, setApplicantCapacity] =
    useState<ApplicantCapacity>('Owner');
  const [selectedDocType, setSelectedDocType] = useState<PropertyDocumentType>(
    'OwnershipCertificate',
  );
  const [stagedDocs, setStagedDocs] = useState<readonly StagedDocument[]>([]);

  const [geoStatus, setGeoStatus] = useState<string | null>(null);
  const [geoPending, setGeoPending] = useState(false);
  const [uploading, setUploading] = useState(false);
  const [uploadError, setUploadError] = useState<unknown>(null);
  const [submitting, setSubmitting] = useState(false);
  const [submitError, setSubmitError] = useState<unknown>(null);
  const [versionRefreshed, setVersionRefreshed] = useState(false);
  const [fieldErrors, setFieldErrors] = useState<FieldErrors>({});
  const [catalogTick, setCatalogTick] = useState(0);
  const [wardTick, setWardTick] = useState(0);

  const mountedRef = useRef(true);
  const submitInFlightRef = useRef(false);
  const uploadInFlightRef = useRef(false);
  const hydratedIdRef = useRef<string | null>(null);
  const uploadAbortRef = useRef<AbortController | null>(null);
  const formRef = useRef<HTMLFormElement | null>(null);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      uploadAbortRef.current?.abort();
    };
  }, []);

  // Load public catalogs (property types and provinces).
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    Promise.all([
      getPropertyTypes(signal, catalogFetcher),
      getProvinces(signal, catalogFetcher),
    ]).then(
      ([types, provinces]) => {
        if (signal.aborted || !mountedRef.current) return;
        setCatalogState({ status: 'ready', types, provinces });
        setPropertyTypeCode((prev) => prev || (types[0]?.code ?? ''));
      },
      (error: unknown) => {
        if (signal.aborted || !mountedRef.current) return;
        setCatalogState({
          status: 'error',
          types: [],
          provinces: [],
          error,
        });
      },
    );
    return () => controller.abort();
  }, [catalogFetcher, catalogTick]);

  // Only a code the catalogue still lists is shown and sent. The API returns
  // the submitted codes even after the area went out of use.
  const provinces = catalogState?.provinces ?? [];
  const provinceCode = provinces.some(({ code }) => code === provinceInput)
    ? provinceInput
    : '';
  const currentWards =
    provinceCode && wardsState?.provinceCode === provinceCode
      ? wardsState.wards
      : [];
  const wardCode = currentWards.some(({ code }) => code === wardInput)
    ? wardInput
    : '';

  // Load wards whenever provinceCode changes, aborting superseded requests.
  useEffect(() => {
    if (!provinceCode) return;
    const controller = new AbortController();
    const { signal } = controller;
    const targetProvince = provinceCode;
    getWardsByProvince(targetProvince, signal, catalogFetcher).then(
      (wards) => {
        if (signal.aborted || !mountedRef.current) return;
        setWardsState({ provinceCode: targetProvince, status: 'ready', wards });
      },
      (error: unknown) => {
        if (signal.aborted || !mountedRef.current) return;
        setWardsState({
          provinceCode: targetProvince,
          status: 'error',
          wards: [],
          error,
        });
      },
    );
    return () => controller.abort();
  }, [catalogFetcher, provinceCode, wardTick]);

  const resubmitKey = mode === 'resubmit' ? targetPropertyId : '';

  // Load existing rejected/replacement-required application when resubmitting.
  useEffect(() => {
    if (!resubmitKey) return;
    const controller = new AbortController();
    const { signal } = controller;
    const key = resubmitKey;
    getOwnedProperty(request, targetPropertyId, signal).then(
      (detail) => {
        if (signal.aborted || !mountedRef.current) return;
        setExistingApp({ key, data: detail, error: null });
        if (hydratedIdRef.current !== detail.property.id) {
          hydratedIdRef.current = detail.property.id;
          setPropertyTypeCode(detail.property.propertyTypeCode);
          setName(detail.property.name);
          setDescription(detail.property.description);
          setAddressLine(detail.property.addressLine);
          setProvinceInput(detail.provinceCode ?? '');
          setWardInput(detail.property.wardCode);
          setLatitude(String(detail.property.latitude));
          setLongitude(String(detail.property.longitude));
          setMonthlyRent(
            detail.property.monthlyRent === null
              ? ''
              : String(detail.property.monthlyRent),
          );
          setApplicantCapacity(detail.applicantCapacity);
          const firstDoc =
            documentTypesByCapacity[detail.applicantCapacity][0] ??
            'OwnershipCertificate';
          setSelectedDocType(firstDoc);
        }
      },
      (error: unknown) => {
        if (signal.aborted || !mountedRef.current) return;
        setExistingApp({ key, data: null, error });
      },
    );
    return () => controller.abort();
  }, [request, resubmitKey, targetPropertyId]);

  const currentExisting =
    resubmitKey && existingApp?.key === resubmitKey ? existingApp : null;

  if (mode === 'resubmit' && !targetPropertyId) {
    return (
      <section className="prop-page">
        <h1>Nộp lại hồ sơ tài sản</h1>
        <p role="alert">Thiếu mã tài sản cần nộp lại.</p>
        <Link to="/tai-san">Về danh sách tài sản</Link>
      </section>
    );
  }

  if (mode === 'resubmit' && !currentExisting) {
    return (
      <section className="prop-page">
        <h1>Nộp lại hồ sơ tài sản</h1>
        <p role="status">Đang tải thông tin hồ sơ cần chỉnh sửa…</p>
      </section>
    );
  }

  if (mode === 'resubmit' && currentExisting?.error) {
    return (
      <section className="prop-page">
        <h1>Nộp lại hồ sơ tài sản</h1>
        <p role="alert">{propertyLoadErrorMessage(currentExisting.error)}</p>
        <Link to="/tai-san">Về danh sách tài sản</Link>
      </section>
    );
  }

  const propertyTypes = catalogState?.types ?? [];
  const selectedType = propertyTypes.find(
    (item) => item.code === propertyTypeCode,
  );
  const areaLost = mode === 'resubmit' && provinces.length > 0 && !provinceCode;
  const wardLost =
    Boolean(wardInput) &&
    !wardCode &&
    wardsState?.status === 'ready' &&
    wardsState.provinceCode === provinceCode;
  const wardsLoading =
    Boolean(provinceCode) && wardsState?.provinceCode !== provinceCode;

  function handleUseBrowserLocation() {
    if (geoPending) return;
    if (
      typeof navigator === 'undefined' ||
      !navigator.geolocation ||
      typeof navigator.geolocation.getCurrentPosition !== 'function'
    ) {
      setGeoStatus(
        'Trình duyệt hiện không hỗ trợ định vị. Hãy nhập trực tiếp vĩ độ và kinh độ.',
      );
      return;
    }
    setGeoPending(true);
    setGeoStatus('Đang lấy tọa độ từ trình duyệt…');
    navigator.geolocation.getCurrentPosition(
      (position) => {
        if (!mountedRef.current) return;
        const lat = Number(position.coords.latitude.toFixed(7));
        const lng = Number(position.coords.longitude.toFixed(7));
        setLatitude(String(lat));
        setLongitude(String(lng));
        setGeoPending(false);
        setGeoStatus(
          'Đã điền tọa độ từ trình duyệt. Bạn có thể chỉnh lại nếu cần.',
        );
      },
      () => {
        if (!mountedRef.current) return;
        setGeoPending(false);
        setGeoStatus(
          'Không thể lấy vị trí từ trình duyệt. Hãy kiểm tra quyền định vị hoặc nhập tọa độ thủ công.',
        );
      },
      { enableHighAccuracy: true, timeout: 10_000, maximumAge: 0 },
    );
  }

  async function handleDocumentUpload(file: File | null) {
    if (!file || uploadInFlightRef.current) return;
    if (stagedDocs.length >= 10) {
      setUploadError(new IdentityError(400, 'property_invalid_submission'));
      return;
    }
    uploadInFlightRef.current = true;
    const controller = new AbortController();
    uploadAbortRef.current = controller;
    setUploading(true);
    setUploadError(null);
    try {
      const receipt = await uploadPropertyDocument(
        request,
        file,
        mode === 'resubmit' ? targetPropertyId : undefined,
        controller.signal,
      );
      if (!mountedRef.current) return;
      setStagedDocs((prev) => [
        ...prev,
        {
          uploadId: receipt.uploadId,
          documentType: selectedDocType,
          fileName: file.name,
          size: receipt.size,
        },
      ]);
      setFieldErrors((prev) => {
        const next = { ...prev };
        delete next.documents;
        return next;
      });
    } catch (error) {
      if (!mountedRef.current) return;
      setUploadError(error);
    } finally {
      uploadInFlightRef.current = false;
      if (mountedRef.current) setUploading(false);
    }
  }

  function validateForm(): {
    errors: FieldErrors;
    latNum: number | null;
    lngNum: number | null;
    rentNum: number | null;
  } {
    const errors: FieldErrors = {};
    if (!propertyTypeCode.trim()) {
      errors.propertyTypeCode = 'Hãy chọn loại tài sản.';
    }
    if (!name.trim() || name.trim().length > 255) {
      errors.name = 'Hãy nhập tên tài sản (tối đa 255 ký tự).';
    }
    if (!description.trim() || description.trim().length > 5000) {
      errors.description = 'Hãy nhập mô tả tài sản (tối đa 5000 ký tự).';
    }
    if (!provinceCode.trim()) {
      errors.provinceCode = 'Hãy chọn tỉnh hoặc thành phố.';
    }
    if (!wardCode.trim()) {
      errors.wardCode = 'Hãy chọn xã hoặc phường.';
    }
    if (!addressLine.trim() || addressLine.trim().length > 500) {
      errors.addressLine = 'Hãy nhập địa chỉ chi tiết (tối đa 500 ký tự).';
    }
    const latNum = validCoordinate(latitude, -90, 90);
    if (latNum === null) {
      errors.latitude =
        'Vĩ độ phải nằm trong khoảng -90 đến 90, tối đa 7 chữ số thập phân.';
    }
    const lngNum = validCoordinate(longitude, -180, 180);
    if (lngNum === null) {
      errors.longitude =
        'Kinh độ phải nằm trong khoảng -180 đến 180, tối đa 7 chữ số thập phân.';
    }
    let rentNum: number | null = null;
    if (selectedType?.rentalMode === 'WholeProperty' && monthlyRent.trim()) {
      rentNum = validPositiveMoney(monthlyRent);
      if (rentNum === null) {
        errors.monthlyRent = 'Giá thuê nguyên căn phải là số dương hợp lệ.';
      }
    }
    if (
      stagedDocs.length === 0 ||
      !hasRequiredDocumentsForCapacity(
        applicantCapacity,
        stagedDocs.map((item) => item.documentType),
      )
    ) {
      errors.documents = `Chưa đủ giấy tờ theo tư cách "${capacityLabels[applicantCapacity]}". ${capacityRequirementText[applicantCapacity]}`;
    }
    return { errors, latNum, lngNum, rentNum };
  }

  // Takes the new version only. Everything the user typed stays in the form.
  async function refreshVersion() {
    try {
      const data = await getOwnedProperty(request, targetPropertyId);
      if (!mountedRef.current) return;
      setExistingApp({ key: resubmitKey, data, error: null });
      setVersionRefreshed(true);
    } catch {
      // The message about the stale version stays, and the user can send again.
    }
  }

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (submitInFlightRef.current || uploading) return;
    setSubmitError(null);
    setVersionRefreshed(false);

    const { errors, latNum, lngNum, rentNum } = validateForm();
    setFieldErrors(errors);
    const firstKey = Object.keys(errors)[0];
    if (firstKey || latNum === null || lngNum === null) {
      const target = formRef.current?.querySelector<HTMLElement>(
        `[name="${firstKey}"]`,
      );
      target?.focus();
      return;
    }

    submitInFlightRef.current = true;
    setSubmitting(true);
    try {
      const payload = {
        propertyTypeCode: propertyTypeCode.trim(),
        name: name.trim(),
        description: description.trim(),
        addressLine: addressLine.trim(),
        provinceCode: provinceCode.trim(),
        wardCode: wardCode.trim(),
        latitude: latNum,
        longitude: lngNum,
        applicantCapacity,
        documents: stagedDocs.map((item) => ({
          uploadId: item.uploadId,
          documentType: item.documentType,
        })),
        monthlyRent:
          selectedType?.rentalMode === 'WholeProperty' ? rentNum : null,
        ...(mode === 'resubmit' && currentExisting?.data
          ? { expectedVersion: currentExisting.data.property.version }
          : {}),
      };
      const saved =
        mode === 'resubmit'
          ? await resubmitProperty(request, targetPropertyId, payload)
          : await submitProperty(request, payload);
      if (!mountedRef.current) return;
      void navigate(`/tai-san/${saved.id}`, { replace: true });
    } catch (error) {
      if (!mountedRef.current) return;
      setSubmitError(error);
      if (
        mode === 'resubmit' &&
        error instanceof IdentityError &&
        error.code === 'property_stale_application'
      ) {
        await refreshVersion();
      }
    } finally {
      submitInFlightRef.current = false;
      if (mountedRef.current) setSubmitting(false);
    }
  }

  const submitCode =
    submitError instanceof IdentityError ? submitError.code : null;
  const unknownOutcome = submitError !== null && isUnknownOutcome(submitError);

  return (
    <section className="prop-page" aria-labelledby="prop-submit-heading">
      <header className="prop-header">
        <h1 id="prop-submit-heading">
          {mode === 'resubmit'
            ? 'Sửa và nộp lại hồ sơ tài sản'
            : 'Nộp hồ sơ tài sản'}
        </h1>
        <p className="prop-muted">
          Điền thông tin tài sản, tọa độ và tải lên giấy tờ chứng minh quyền cho
          thuê. Nếu đóng trang trước khi nộp, bạn cần nhập lại từ đầu.
        </p>
      </header>

      {mode === 'resubmit' &&
        currentExisting?.data?.property.rejectedReason && (
          <div className="prop-sim-banner" role="note">
            <strong>Lý do từ chối trước đó:</strong>{' '}
            {currentExisting.data.property.rejectedReason}
          </div>
        )}

      {catalogState === null && (
        <p role="status">Đang tải danh mục loại tài sản và địa giới…</p>
      )}

      {catalogState?.status === 'error' && (
        <div className="prop-card">
          <p role="alert">{propertyErrorMessage(catalogState.error)}</p>
          <button
            type="button"
            className="btn-secondary"
            onClick={() => setCatalogTick((value) => value + 1)}
          >
            Tải lại danh mục
          </button>
        </div>
      )}

      {catalogState?.status === 'ready' && provinces.length === 0 && (
        <p role="status" className="prop-sim-banner">
          Hệ thống hiện chưa có danh mục tỉnh, thành phố. Hãy liên hệ quản trị
          viên nhập danh mục địa giới trước khi nộp hồ sơ.
        </p>
      )}

      <form
        ref={formRef}
        className="prop-card prop-form"
        noValidate
        aria-busy={submitting}
        onSubmit={(event) => void handleSubmit(event)}
      >
        <h2>Thông tin chung</h2>

        <label htmlFor="prop-type">
          Loại tài sản
          <select
            id="prop-type"
            name="propertyTypeCode"
            value={propertyTypeCode}
            aria-invalid={Boolean(fieldErrors.propertyTypeCode)}
            aria-describedby={
              fieldErrors.propertyTypeCode ? 'err-propertyTypeCode' : undefined
            }
            onChange={(event) => setPropertyTypeCode(event.target.value)}
          >
            <option value="">Chọn loại tài sản</option>
            {propertyTypes.map((item) => (
              <option key={item.code} value={item.code}>
                {item.name}
              </option>
            ))}
          </select>
          {fieldErrors.propertyTypeCode && (
            <span id="err-propertyTypeCode" className="prop-field-error">
              {fieldErrors.propertyTypeCode}
            </span>
          )}
        </label>

        <label htmlFor="prop-name">
          Tên tài sản
          <input
            id="prop-name"
            name="name"
            type="text"
            maxLength={255}
            value={name}
            aria-invalid={Boolean(fieldErrors.name)}
            aria-describedby={fieldErrors.name ? 'err-name' : undefined}
            onChange={(event) => setName(event.target.value)}
          />
          {fieldErrors.name && (
            <span id="err-name" className="prop-field-error">
              {fieldErrors.name}
            </span>
          )}
        </label>

        <label htmlFor="prop-description">
          Mô tả tài sản
          <textarea
            id="prop-description"
            name="description"
            maxLength={5000}
            value={description}
            aria-invalid={Boolean(fieldErrors.description)}
            aria-describedby={
              fieldErrors.description ? 'err-description' : undefined
            }
            onChange={(event) => setDescription(event.target.value)}
          />
          {fieldErrors.description && (
            <span id="err-description" className="prop-field-error">
              {fieldErrors.description}
            </span>
          )}
        </label>

        {selectedType?.rentalMode === 'WholeProperty' && (
          <label htmlFor="prop-rent">
            Giá thuê nguyên căn dự kiến (VND / tháng, tùy chọn)
            <input
              id="prop-rent"
              name="monthlyRent"
              type="text"
              inputMode="decimal"
              value={monthlyRent}
              aria-invalid={Boolean(fieldErrors.monthlyRent)}
              aria-describedby={
                fieldErrors.monthlyRent ? 'err-monthlyRent' : undefined
              }
              onChange={(event) => setMonthlyRent(event.target.value)}
            />
            {fieldErrors.monthlyRent && (
              <span id="err-monthlyRent" className="prop-field-error">
                {fieldErrors.monthlyRent}
              </span>
            )}
          </label>
        )}

        <h2>Địa chỉ và tọa độ</h2>
        {areaLost && (
          <p role="status">
            Chưa lấy lại được tỉnh và xã đã nộp. Hãy chọn lại hai ô dưới đây.
          </p>
        )}
        {wardLost && (
          <p role="status">
            Xã, phường đã nộp không còn trong danh mục. Hãy chọn lại.
          </p>
        )}

        <div className="prop-two-col">
          <label htmlFor="prop-province">
            Tỉnh, thành phố
            <select
              id="prop-province"
              name="provinceCode"
              value={provinceCode}
              disabled={provinces.length === 0}
              aria-invalid={Boolean(fieldErrors.provinceCode)}
              aria-describedby={
                fieldErrors.provinceCode ? 'err-provinceCode' : undefined
              }
              onChange={(event) => {
                setProvinceInput(event.target.value);
                setWardInput('');
              }}
            >
              <option value="">Chọn tỉnh, thành phố</option>
              {provinces.map((item) => (
                <option key={item.code} value={item.code}>
                  {item.name}
                </option>
              ))}
            </select>
            {fieldErrors.provinceCode && (
              <span id="err-provinceCode" className="prop-field-error">
                {fieldErrors.provinceCode}
              </span>
            )}
          </label>

          <label htmlFor="prop-ward">
            Xã, phường
            <select
              id="prop-ward"
              name="wardCode"
              value={wardCode}
              disabled={!provinceCode || wardsLoading}
              aria-invalid={Boolean(fieldErrors.wardCode)}
              aria-describedby={
                fieldErrors.wardCode ? 'err-wardCode' : undefined
              }
              onChange={(event) => setWardInput(event.target.value)}
            >
              <option value="">
                {wardsLoading ? 'Đang tải xã, phường…' : 'Chọn xã, phường'}
              </option>
              {currentWards.map((item) => (
                <option key={item.code} value={item.code}>
                  {item.name}
                </option>
              ))}
            </select>
            {fieldErrors.wardCode && (
              <span id="err-wardCode" className="prop-field-error">
                {fieldErrors.wardCode}
              </span>
            )}
          </label>
        </div>

        {wardsState?.status === 'error' &&
          wardsState.provinceCode === provinceCode && (
            <div role="alert">
              <p>{propertyErrorMessage(wardsState.error)}</p>
              <button
                type="button"
                className="btn-secondary"
                onClick={() => {
                  setWardsState(null);
                  setWardTick((value) => value + 1);
                }}
              >
                Tải lại xã, phường
              </button>
            </div>
          )}

        <label htmlFor="prop-address">
          Địa chỉ chi tiết (số nhà, tên đường)
          <input
            id="prop-address"
            name="addressLine"
            type="text"
            maxLength={500}
            value={addressLine}
            aria-invalid={Boolean(fieldErrors.addressLine)}
            aria-describedby={
              fieldErrors.addressLine ? 'err-addressLine' : undefined
            }
            onChange={(event) => setAddressLine(event.target.value)}
          />
          {fieldErrors.addressLine && (
            <span id="err-addressLine" className="prop-field-error">
              {fieldErrors.addressLine}
            </span>
          )}
        </label>

        <div className="prop-two-col">
          <label htmlFor="prop-lat">
            Vĩ độ
            <input
              id="prop-lat"
              name="latitude"
              type="text"
              inputMode="decimal"
              value={latitude}
              aria-invalid={Boolean(fieldErrors.latitude)}
              aria-describedby={
                fieldErrors.latitude ? 'err-latitude' : undefined
              }
              onChange={(event) => setLatitude(event.target.value)}
            />
            {fieldErrors.latitude && (
              <span id="err-latitude" className="prop-field-error">
                {fieldErrors.latitude}
              </span>
            )}
          </label>

          <label htmlFor="prop-lng">
            Kinh độ
            <input
              id="prop-lng"
              name="longitude"
              type="text"
              inputMode="decimal"
              value={longitude}
              aria-invalid={Boolean(fieldErrors.longitude)}
              aria-describedby={
                fieldErrors.longitude ? 'err-longitude' : undefined
              }
              onChange={(event) => setLongitude(event.target.value)}
            />
            {fieldErrors.longitude && (
              <span id="err-longitude" className="prop-field-error">
                {fieldErrors.longitude}
              </span>
            )}
          </label>
        </div>

        <div className="prop-actions">
          <button
            type="button"
            className="btn-secondary"
            disabled={geoPending}
            aria-disabled={geoPending}
            onClick={handleUseBrowserLocation}
          >
            {geoPending ? 'Đang lấy vị trí…' : 'Lấy vị trí hiện tại'}
          </button>
          <span className="prop-hint">
            Trình duyệt chỉ đọc vị trí khi bạn bấm nút này, không gọi bản đồ bên
            ngoài.
          </span>
        </div>
        {geoStatus && <p role="status">{geoStatus}</p>}

        <h2>Tư cách pháp lý và giấy tờ</h2>

        <label htmlFor="prop-capacity">
          Tư cách người nộp hồ sơ
          <select
            id="prop-capacity"
            name="applicantCapacity"
            value={applicantCapacity}
            onChange={(event) => {
              const next = event.target.value as ApplicantCapacity;
              setApplicantCapacity(next);
              const firstAllowed =
                documentTypesByCapacity[next][0] ?? 'OwnershipCertificate';
              setSelectedDocType(firstAllowed);
            }}
          >
            {allCapacities.map((item) => (
              <option key={item} value={item}>
                {capacityLabels[item]}
              </option>
            ))}
          </select>
          <span className="prop-hint">
            {capacityRequirementText[applicantCapacity]}
          </span>
        </label>

        <div className="prop-two-col">
          <label htmlFor="prop-doc-type">
            Loại giấy tờ tải lên
            <select
              id="prop-doc-type"
              name="documentType"
              value={selectedDocType}
              onChange={(event) =>
                setSelectedDocType(event.target.value as PropertyDocumentType)
              }
            >
              {documentTypesByCapacity[applicantCapacity].map((docType) => (
                <option key={docType} value={docType}>
                  {documentTypeLabels[docType]}
                </option>
              ))}
            </select>
          </label>

          <label htmlFor="prop-doc-file">
            Chọn tệp giấy tờ (JPEG, PNG, WebP, PDF tối đa 10 MB)
            <input
              id="prop-doc-file"
              name="documents"
              type="file"
              accept=".jpg,.jpeg,.png,.webp,.pdf,image/jpeg,image/png,image/webp,application/pdf"
              disabled={uploading || submitting}
              aria-invalid={Boolean(fieldErrors.documents)}
              aria-describedby={
                fieldErrors.documents ? 'err-documents' : undefined
              }
              onChange={(event) => {
                const file = event.currentTarget.files?.[0] ?? null;
                event.currentTarget.value = '';
                void handleDocumentUpload(file);
              }}
            />
          </label>
        </div>

        {uploading && <p role="status">Đang tải giấy tờ lên kho riêng tư…</p>}
        {uploadError !== null && (
          <p role="alert">{propertyErrorMessage(uploadError)}</p>
        )}
        {fieldErrors.documents && (
          <p id="err-documents" role="alert" className="prop-field-error">
            {fieldErrors.documents}
          </p>
        )}

        {stagedDocs.length > 0 && (
          <ul className="prop-list" aria-label="Giấy tờ đã tải lên cho hồ sơ">
            {stagedDocs.map((doc) => (
              <li key={doc.uploadId} className="prop-list-item">
                <div className="prop-list-head">
                  <strong>{documentTypeLabels[doc.documentType]}</strong>
                  <button
                    type="button"
                    className="btn-secondary"
                    disabled={submitting}
                    onClick={() =>
                      setStagedDocs((prev) =>
                        prev.filter((item) => item.uploadId !== doc.uploadId),
                      )
                    }
                  >
                    Gỡ tệp
                  </button>
                </div>
                <span className="prop-muted">
                  {doc.fileName} ({Math.max(1, Math.round(doc.size / 1024))} KB)
                </span>
              </li>
            ))}
          </ul>
        )}

        {submitError !== null && (
          <div role="alert">
            <p>
              {unknownOutcome
                ? 'Chưa rõ máy chủ đã nhận hồ sơ hay chưa. Xem danh sách hồ sơ trước khi gửi lại. Dữ liệu bạn nhập vẫn còn trên trang này.'
                : propertyErrorMessage(submitError)}
            </p>
            {submitCode === 'property_stale_application' && (
              <p>
                {versionRefreshed
                  ? 'Đã lấy phiên bản mới nhất và giữ nguyên phần bạn nhập. Kiểm tra rồi bấm gửi lại.'
                  : 'Chưa lấy được phiên bản mới nhất. Phần bạn nhập vẫn còn, bấm gửi lại để thử tiếp.'}
              </p>
            )}
            {(unknownOutcome ||
              submitCode === 'property_first_application_exists' ||
              submitCode === 'property_state_conflict') && (
              <p>
                <Link to="/tai-san" target="_blank">
                  Mở danh sách hồ sơ trong tab mới
                </Link>
              </p>
            )}
            {submitCode === 'property_kyc_required' && (
              <p>
                <Link to="/kyc" target="_blank">
                  Đi tới xác minh danh tính trong tab mới
                </Link>
              </p>
            )}
          </div>
        )}

        <div className="prop-actions">
          <button
            type="submit"
            className="btn-primary"
            disabled={submitting || uploading}
            aria-disabled={submitting || uploading}
          >
            {submitting
              ? 'Đang gửi hồ sơ…'
              : mode === 'resubmit'
                ? 'Gửi lại hồ sơ'
                : 'Nộp hồ sơ tài sản'}
          </button>
          <Link to="/tai-san">Quay lại danh sách</Link>
        </div>
      </form>
    </section>
  );
}

export function PropertySubmissionPage(props: SubmissionProps) {
  return (
    <PropertyAccess
      title={
        props.mode === 'resubmit'
          ? 'Nộp lại hồ sơ tài sản'
          : 'Nộp hồ sơ tài sản'
      }
    >
      {(_account, request) => <Submission {...props} request={request} />}
    </PropertyAccess>
  );
}
