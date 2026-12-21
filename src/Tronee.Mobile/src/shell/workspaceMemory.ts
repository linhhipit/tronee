import {
  updateMobileShell,
  type CustomerMode,
  type MobileShellAction,
  type MobileShellProjection,
  type MobileShellState,
  type ShellAccessRequest,
} from "./navigation.ts";

export interface WorkspaceStorage {
  read(deviceId: string, accountId: string): Promise<string | null>;
  write(deviceId: string, accountId: string, mode: CustomerMode): Promise<void>;
}

// Keep one instance for the device. Apply state immediately and handle the
// separate save promise so storage cannot block workspace navigation.
export function createWorkspaceMemory(
  storage: WorkspaceStorage,
  deviceId: string,
) {
  const writes = new Map<string, Promise<void>>();

  return {
    async restoreAccess(
      request: ShellAccessRequest,
      projection: MobileShellProjection,
    ): Promise<Extract<MobileShellAction, { type: "access-resolved" }>> {
      const { accountId } = request;
      await writes.get(accountId)?.catch(() => {});
      const stored = await storage.read(deviceId, accountId).catch(() => null);
      return {
        type: "access-resolved",
        request,
        projection,
        rememberedMode:
          stored === "tenant" || stored === "landlord" ? stored : null,
      };
    },

    apply(state: MobileShellState, action: MobileShellAction) {
      const next = updateMobileShell(state, action);
      if (
        action.type !== "switch-mode" ||
        next.access.status !== "ready" ||
        next.mode !== action.mode
      ) {
        return { state: next, saved: null };
      }

      const { accountId } = next.access;
      const previous = writes.get(accountId);
      const saved = (previous?.catch(() => {}) ?? Promise.resolve()).then(() =>
        storage.write(deviceId, accountId, action.mode),
      );
      writes.set(accountId, saved);
      function removeCompletedWrite() {
        if (writes.get(accountId) === saved) writes.delete(accountId);
      }
      void saved.then(removeCompletedWrite, removeCompletedWrite);
      return { state: next, saved };
    },
  };
}
