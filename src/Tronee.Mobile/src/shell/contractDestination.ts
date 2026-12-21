export function parseContractId(value: unknown): string | null {
  if (
    typeof value !== "string" ||
    value.length !== 36 ||
    !/^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/i.test(value)
  ) {
    return null;
  }
  return value.toLowerCase();
}
