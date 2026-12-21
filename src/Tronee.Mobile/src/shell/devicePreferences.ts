import { requireOptionalNativeModule } from "expo";
import type { DeepLinkIntentStorage } from "./deepLink";
import type { WorkspaceStorage } from "./workspaceMemory";

type FileSystem = {
  cacheDirectory: string | null;
  getInfoAsync(uri: string, options: object): Promise<{ exists: boolean }>;
  readAsStringAsync(uri: string, options: object): Promise<string>;
  writeAsStringAsync(
    uri: string,
    value: string,
    options: object,
  ): Promise<void>;
  deleteAsync(uri: string, options: { idempotent: true }): Promise<void>;
};

// Expo SDK 58 already installs and links this module as a dependency of Expo.
// Keep the native boundary here. Only local preferences and parsed destinations
// go here. Neither the access token nor the native refresh cookie is read/written.
const files = requireOptionalNativeModule<FileSystem>("ExponentFileSystem");

function localFile(key: string) {
  if (!files?.cacheDirectory) throw new Error("Bộ nhớ thiết bị chưa khả dụng.");
  return files.cacheDirectory.replace(/\/?$/, "/") + "tronee-" + key;
}

async function read(key: string) {
  const uri = localFile(key);
  if (!(await files!.getInfoAsync(uri, {})).exists) return null;
  return files!.readAsStringAsync(uri, {});
}

async function write(key: string, value: string | null) {
  const uri = localFile(key);
  if (value === null) await files!.deleteAsync(uri, { idempotent: true });
  else await files!.writeAsStringAsync(uri, value, {});
}

export function createDevicePreferences(origin: string) {
  const namespace = Array.from(origin, (char) =>
    char.charCodeAt(0).toString(16).padStart(2, "0"),
  ).join("");
  const sessionFile = namespace + "-signed-in";
  const linkFile = namespace + "-pending-link.json";
  const clearLegacyRestoreFlag = () => write(sessionFile, null);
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
