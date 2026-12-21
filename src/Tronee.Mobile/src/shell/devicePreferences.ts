import { requireOptionalNativeModule } from "expo";
import type { DeepLinkIntentStorage } from "./deepLink";
import type { WorkspaceStorage } from "./workspaceMemory";

type FileSystem = {
  cacheDirectory: string | null;
  documentDirectory: string | null;
  getInfoAsync(uri: string, options: object): Promise<{ exists: boolean }>;
  readAsStringAsync(uri: string, options: object): Promise<string>;
  writeAsStringAsync(
    uri: string,
    value: string,
    options: object,
  ): Promise<void>;
  deleteAsync(uri: string, options: { idempotent: true }): Promise<void>;
};

// Expo SDK 58 already links this module. Store local preferences and parsed
// destinations here. The access token and native refresh cookie stay separate.
const files = requireOptionalNativeModule<FileSystem>("ExponentFileSystem");

function localFile(directory: string | null | undefined, key: string) {
  return directory ? directory.replace(/\/?$/, "/") + "tronee-" + key : null;
}

function documentFile(key: string) {
  const uri = localFile(files?.documentDirectory, key);
  if (!uri) throw new Error("Bộ nhớ thiết bị chưa khả dụng.");
  return uri;
}

async function readFile(uri: string | null) {
  if (!uri || !(await files!.getInfoAsync(uri, {})).exists) return null;
  return files!.readAsStringAsync(uri, {});
}

async function deleteFile(uri: string | null) {
  if (uri) await files!.deleteAsync(uri, { idempotent: true });
}

export function createDevicePreferences(origin: string) {
  const namespace = Array.from(origin, (char) =>
    char.charCodeAt(0).toString(16).padStart(2, "0"),
  ).join("");
  const sessionFile = namespace + "-signed-in";
  const linkFile = namespace + "-pending-link.json";
  const pending = new Map<string, Promise<void>>();

  // A migration read and a concurrent write or cancellation share one queue.
  function serialize<T>(key: string, operation: () => Promise<T>) {
    const next = (pending.get(key) ?? Promise.resolve()).then(operation);
    const settled = next.then(
      () => {},
      () => {},
    );
    pending.set(key, settled);
    void settled.then(() => {
      if (pending.get(key) === settled) pending.delete(key);
    });
    return next;
  }

  function read(key: string) {
    return serialize(key, async () => {
      const durable = documentFile(key);
      const current = await readFile(durable);
      if (current !== null) return current;

      const legacy = localFile(files?.cacheDirectory, key);
      const previous = await readFile(legacy);
      if (previous === null) return null;
      try {
        await files!.writeAsStringAsync(durable, previous, {});
        await deleteFile(legacy);
      } catch {
        // Keep old data readable when the copy cannot yet finish.
      }
      return previous;
    });
  }

  function write(key: string, value: string | null) {
    return serialize(key, async () => {
      const durable = documentFile(key);
      const legacy = localFile(files?.cacheDirectory, key);
      if (value === null) {
        // Remove the fallback first so a cancelled intent cannot migrate back.
        await deleteFile(legacy);
        await deleteFile(durable);
      } else {
        await files!.writeAsStringAsync(durable, value, {});
        await deleteFile(legacy);
      }
    });
  }

  async function clearLegacyRestoreFlag() {
    const results = await Promise.allSettled([
      deleteFile(localFile(files?.documentDirectory, sessionFile)),
      deleteFile(localFile(files?.cacheDirectory, sessionFile)),
    ]);
    const failed = results.find((result) => result.status === "rejected");
    if (failed) throw failed.reason;
  }

  const links: DeepLinkIntentStorage = {
    async read() {
      const value = await read(linkFile);
      return value === null ? null : JSON.parse(value);
    },
    write: (intent) => write(linkFile, intent ? JSON.stringify(intent) : null),
  };
  const workspaces: WorkspaceStorage = {
    read: (_device, id) => read(namespace + "-workspace-" + id),
    write: (_device, id, mode) => write(namespace + "-workspace-" + id, mode),
  };
  return { clearLegacyRestoreFlag, links, workspaces };
}
