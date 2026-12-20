export type ViewStatePresentation = {
  readonly label: string;
  readonly tone: 'neutral' | 'warning' | 'error';
  readonly role: 'status' | 'alert';
};

const presentations = {
  unknown: {
    label: 'Chưa xác định được trạng thái.',
    tone: 'neutral',
    role: 'status',
  },
  loading: { label: 'Đang tải…', tone: 'neutral', role: 'status' },
  empty: { label: 'Chưa có nội dung.', tone: 'neutral', role: 'status' },
  forbidden: {
    label: 'Bạn không có quyền truy cập.',
    tone: 'warning',
    role: 'status',
  },
  'not-found': {
    label: 'Không tìm thấy nội dung.',
    tone: 'warning',
    role: 'status',
  },
  conflict: { label: 'Dữ liệu đã thay đổi.', tone: 'warning', role: 'alert' },
  error: { label: 'Đã xảy ra lỗi.', tone: 'error', role: 'alert' },
} as const satisfies Record<string, ViewStatePresentation>;

// Use the role for an in-place update. On navigation, render the label with
// the page heading and move focus to the new page content.
export function describeViewState(state: unknown): ViewStatePresentation {
  if (typeof state === 'string' && Object.hasOwn(presentations, state)) {
    return { ...presentations[state as keyof typeof presentations] };
  }
  return { ...presentations.unknown };
}
