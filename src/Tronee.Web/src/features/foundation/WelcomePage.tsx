import { useState, type ReactNode } from 'react';
import { checkLiveness } from './healthApi';
import type { HealthResult } from './healthApi';

type HealthState = 'idle' | 'checking' | HealthResult;

const healthMessages: Record<HealthState, string> = {
  idle: '',
  checking: 'Đang kiểm tra kết nối…',
  available: 'API đang hoạt động.',
  unavailable: 'Không thể kết nối với API. Vui lòng thử lại.',
  timeout: 'API phản hồi quá chậm. Vui lòng thử lại.',
};

export function WelcomePage({ children }: { children?: ReactNode }) {
  const [health, setHealth] = useState<HealthState>('idle');

  async function handleCheck() {
    if (health === 'checking') return;

    setHealth('checking');
    setHealth(await checkLiveness());
  }

  return (
    <>
      <h1>Tronee</h1>
      <p className="intro">Chào mừng bạn đến với Tronee.</p>
      {children}

      <section className="health" aria-labelledby="health-title">
        <h2 id="health-title">Kết nối API</h2>
        <button
          type="button"
          aria-disabled={health === 'checking'}
          onClick={handleCheck}
        >
          Kiểm tra kết nối
        </button>
        <p role="status" className="health-message">
          {healthMessages[health]}
        </p>
      </section>
    </>
  );
}
