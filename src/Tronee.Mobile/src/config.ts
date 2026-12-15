export type ApiConfiguration =
  | { status: "unconfigured" | "invalid" }
  | { status: "configured"; origin: string };

export function readApiConfiguration(
  value: string | undefined,
): ApiConfiguration {
  if (!value?.trim()) {
    return { status: "unconfigured" };
  }

  // Accept an origin with an optional trailing slash before URL normalization.
  if (value !== value.trim() || !/^https:\/\/[^/?#\\@\s]+\/?$/i.test(value)) {
    return { status: "invalid" };
  }

  try {
    return { status: "configured", origin: new URL(value).origin };
  } catch {
    return { status: "invalid" };
  }
}
