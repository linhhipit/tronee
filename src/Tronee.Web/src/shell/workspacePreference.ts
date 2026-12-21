import {
  buildShellNavigation,
  type ShellSession,
  type ShellWorkspace,
} from './navigation.ts';

export type AccountWorkspace = Exclude<ShellWorkspace, 'public'>;

export type WorkspaceStorage = {
  read(accountId: string): AccountWorkspace | null;
  write(accountId: string, workspace: AccountWorkspace): void;
};

const prefix = 'tronee.workspace.v1:';

export function createWorkspaceStorage(
  storage: Pick<Storage, 'getItem' | 'setItem'> | null,
): WorkspaceStorage {
  return {
    read(accountId) {
      try {
        const value = storage?.getItem(prefix + accountId);
        return value === 'tenant' || value === 'landlord' || value === 'admin'
          ? value
          : null;
      } catch {
        return null;
      }
    },
    write(accountId, workspace) {
      try {
        storage?.setItem(prefix + accountId, workspace);
      } catch {
        // An unavailable browser store does not prevent switching in this session.
      }
    },
  };
}

export function resolveWorkspace(
  session: ShellSession,
  accountId: string,
  storage: WorkspaceStorage,
  current?: AccountWorkspace,
): AccountWorkspace | null {
  const preferred = current ?? storage.read(accountId);
  const navigation = buildShellNavigation(session);
  if (preferred && navigation.workspaces.some(({ id }) => id === preferred)) {
    return preferred;
  }
  return navigation.workspace === 'public' ? null : navigation.workspace;
}

export function selectWorkspace(
  session: ShellSession,
  accountId: string,
  storage: WorkspaceStorage,
  workspace: AccountWorkspace,
): AccountWorkspace | null {
  const { workspaces } = buildShellNavigation(session);
  if (!workspaces.some(({ id }) => id === workspace)) return null;
  storage.write(accountId, workspace);
  return workspace;
}
