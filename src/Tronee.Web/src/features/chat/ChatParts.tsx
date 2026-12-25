import { useState, type FormEvent, type ReactNode } from 'react';
import { Link } from 'react-router';
import { formatVnd } from '../listings/listingText';
import { maxBodyLength, type ListingCard } from './chatApi';
import { placeName, placePath } from './chatModel';

export function PlaceCard({ card }: { readonly card: ListingCard }) {
  if (!card.available) {
    return (
      <p className="chat-card chat-muted">
        Chỗ thuê này không còn được công khai.
      </p>
    );
  }
  const { propertyId, roomId, monthlyRent, rentIsFrom } = card;
  return (
    <div className="chat-card">
      <Link to={placePath(propertyId, roomId)}>{placeName(card)}</Link>
      <p className="so-tien">
        {monthlyRent === null
          ? 'Chưa có giá'
          : `${rentIsFrom ? 'Từ ' : ''}${formatVnd(monthlyRent)} mỗi tháng`}
      </p>
    </div>
  );
}

export function Composer({
  label,
  body,
  sending,
  error,
  autoFocus,
  onChange,
  onSend,
  children,
}: {
  readonly label: string;
  readonly body: string;
  readonly sending: boolean;
  readonly error: string | null;
  readonly autoFocus?: boolean;
  readonly onChange: (body: string) => void;
  readonly onSend: () => void;
  readonly children?: ReactNode;
}) {
  const left = maxBodyLength - body.length;
  const [empty, setEmpty] = useState(false);
  const problem = empty ? 'Hãy nhập nội dung tin nhắn.' : error;
  function submit(event: FormEvent) {
    event.preventDefault();
    if (sending) return;
    setEmpty(!body.trim());
    if (body.trim()) onSend();
  }
  return (
    <form className="chat-composer" onSubmit={submit}>
      <label htmlFor="chat-message">{label}</label>
      <textarea
        id="chat-message"
        rows={3}
        maxLength={maxBodyLength}
        value={body}
        readOnly={sending}
        autoFocus={autoFocus}
        aria-describedby="chat-message-left"
        aria-invalid={empty}
        onChange={(event) => {
          setEmpty(false);
          onChange(event.target.value);
        }}
      />
      <p id="chat-message-left" className="chat-muted">
        {left <= 200
          ? `Còn ${left} ký tự.`
          : `Tối đa ${maxBodyLength.toLocaleString('vi-VN')} ký tự.`}
      </p>
      {problem && <p role="alert">{problem}</p>}
      <div className="prop-actions">
        <button type="submit" className="btn-primary" aria-disabled={sending}>
          {sending ? 'Đang gửi…' : 'Gửi tin nhắn'}
        </button>
        {children}
      </div>
    </form>
  );
}
