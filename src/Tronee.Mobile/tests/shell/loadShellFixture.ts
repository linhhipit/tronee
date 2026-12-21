import { readFileSync } from "node:fs";
import ts from "typescript";

export function loadShellFixture<T>(
  name: string,
  modules: Record<string, unknown>,
): T {
  // Run the production module with only the given platform boundaries replaced.
  const source = readFileSync(
    new URL("../../src/shell/" + name, import.meta.url),
    "utf8",
  );
  const { outputText } = ts.transpileModule(source, {
    fileName: name,
    compilerOptions: {
      module: ts.ModuleKind.CommonJS,
      target: ts.ScriptTarget.ES2022,
      jsx: ts.JsxEmit.ReactJSX,
    },
  });
  const exports = {};
  const requireFixture = (id: string) => {
    if (Object.hasOwn(modules, id)) return modules[id];
    throw new Error("No test module for " + id);
  };
  new Function("require", "exports", outputText)(requireFixture, exports);
  return exports as T;
}
