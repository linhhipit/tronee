import { useEffect, useState } from 'react';
import type { AccountRequest } from '../identity/accountRequest';
import type { RoomDetail } from './propertyTypes';
import { listOwnedRooms } from './roomApi';

export type OwnedRooms = {
  // Null until the rooms are known.
  readonly rooms: readonly RoomDetail[] | null;
  readonly error: unknown;
  readonly reload: () => void;
};

// One read of the rooms of a property for every part of the page that shows
// them. Without a property nothing is read.
export function useOwnedRooms(
  request: AccountRequest,
  propertyId: string | null,
): OwnedRooms {
  const [attempt, setAttempt] = useState(0);
  const [result, setResult] = useState<{
    readonly rooms: readonly RoomDetail[] | null;
    readonly error: unknown;
  } | null>(null);

  useEffect(() => {
    if (propertyId === null) return;
    const controller = new AbortController();
    const { signal } = controller;
    listOwnedRooms(request, propertyId, signal).then(
      (rooms) => {
        if (!signal.aborted) setResult({ rooms, error: null });
      },
      (error: unknown) => {
        if (!signal.aborted) setResult({ rooms: null, error });
      },
    );
    return () => {
      controller.abort();
      // The next read starts from nothing, never from rooms read before it.
      setResult(null);
    };
  }, [attempt, propertyId, request]);

  return {
    rooms: result?.rooms ?? null,
    error: result?.error ?? null,
    reload: () => setAttempt((value) => value + 1),
  };
}
