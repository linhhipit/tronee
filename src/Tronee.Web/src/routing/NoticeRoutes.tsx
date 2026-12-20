import { useEffect, useRef, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router';
import { describeViewState } from '../design/viewState';
import {
  beginNoticeNavigation,
  completeNoticeNavigation,
  createNoticeNavigation,
  type NoticeInbox,
  type ContractCheckResult,
} from '../shell/noticeNavigation';

type Notice = NoticeInbox['items'][number] & { title: string };
type Contract =
  | {
      kind: 'authorized';
      contractId: string;
      workspace: 'tenant' | 'landlord';
      title: string;
    }
  | { kind: Exclude<ContractCheckResult['kind'], 'authorized'> };

// The session owner must supply a new sessionKey on every login, including A → A.
// The client reads current, server-authorized records. Never hydrate it from URLs.
export type NoticeClient = {
  readonly sessionKey: string;
  readonly accountId: string;
  readonly workspace: 'tenant' | 'landlord';
  inbox(signal: AbortSignal): Promise<readonly Notice[]>;
  contract(id: string, signal: AbortSignal): Promise<Contract>;
};

function Inbox({ client }: { client: NoticeClient }) {
  const navigate = useNavigate();
  const [state, setState] = useState(() =>
    createNoticeNavigation({
      kind: 'active',
      accountId: client.accountId,
      workspace: client.workspace,
    }),
  );
  const [items, setItems] = useState<readonly Notice[] | null>(null);
  const [failed, setFailed] = useState(false);
  const current = useRef<AbortController | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    client
      .inbox(controller.signal)
      .then((rows) => {
        if (!controller.signal.aborted) setItems(rows);
      })
      .catch(() => {
        if (!controller.signal.aborted) setFailed(true);
      });
    return () => {
      controller.abort();
      current.current?.abort();
    };
  }, [client]);

  async function open(id: string) {
    if (!state.scope || !items) return;
    current.current?.abort();
    const pending = beginNoticeNavigation(
      state,
      { scope: state.scope, items },
      id,
    );
    setState(pending);
    const { check } = pending;
    if (!check) return;
    const controller = new AbortController();
    current.current = controller;
    const { signal } = controller;
    const result = await client
      .contract(check.contractId, signal)
      .catch(() => ({ kind: 'failed' }) as const);
    if (signal.aborted) return;
    const fresh =
      result.kind === 'signed-out'
        ? null
        : await client.inbox(signal).catch(() => null);
    if (signal.aborted) return;
    const scope = check.scope;
    const next = completeNoticeNavigation(
      pending,
      fresh && { scope, items: fresh },
      { ...result, check, scope },
    );
    setState(next.state);
    setItems(fresh);
    if (next.destination)
      void navigate('/hop-dong/' + next.destination.contractId);
  }

  if (!state.scope) return <p role="status">{state.view.label}</p>;
  if (failed || (!items && state.view.status !== 'idle'))
    return (
      <>
        <p role="alert">Chưa tải được thông báo.</p>
        <Link to="/thong-bao">Thử lại</Link>
      </>
    );
  if (!items) return <p role="status">{describeViewState('loading').label}</p>;
  if (!items.length) return <p role="status">Bạn chưa có thông báo.</p>;
  return (
    <>
      <ul className="notices">
        {items.map((item) => (
          <li key={item.id}>
            <button type="button" onClick={() => void open(item.id)}>
              {item.title}
            </button>
          </li>
        ))}
      </ul>
      <p role="status">
        {state.view.status === 'idle' ? '' : state.view.label}
      </p>
    </>
  );
}

function ContractPage({ client, id }: { client: NoticeClient; id: string }) {
  const [result, setResult] = useState<Contract | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    client
      .contract(id, signal)
      .then((record) => {
        if (!signal.aborted) setResult(record);
      })
      .catch(() => {
        if (!signal.aborted) setResult({ kind: 'failed' });
      });
    return () => controller.abort();
  }, [id, client]);
  if (!result) return <p role="status">{describeViewState('loading').label}</p>;
  if (
    result.kind === 'authorized' &&
    result.contractId.toLowerCase() === id &&
    result.workspace === client.workspace
  )
    return <h2>{result.title}</h2>;
  if (result.kind === 'failed')
    return (
      <>
        <p role="alert">Chưa tải được hợp đồng.</p>
        <Link to={'/hop-dong/' + id}>Thử lại</Link>
      </>
    );
  return (
    <p role="status">
      {result.kind === 'signed-out'
        ? 'Vui lòng đăng nhập lại.'
        : 'Không thể mở nội dung này'}
    </p>
  );
}

export function NoticeRoutes({
  client,
  contract,
}: {
  client: NoticeClient | null;
  contract: boolean;
}) {
  const { id } = useParams();
  return (
    <>
      <h1>{contract ? 'Hợp đồng' : 'Thông báo'}</h1>
      {!client ? (
        <p className="intro">Bạn cần đăng nhập để xem nội dung này.</p>
      ) : !contract ? (
        <Inbox client={client} />
      ) : id &&
        /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id) &&
        id.length === 36 ? (
        <ContractPage client={client} id={id.toLowerCase()} />
      ) : (
        <p role="status">{describeViewState('not-found').label}</p>
      )}
      {contract ? (
        <Link to="/thong-bao">Về thông báo</Link>
      ) : (
        <Link to="/">Về trang chủ</Link>
      )}
    </>
  );
}
