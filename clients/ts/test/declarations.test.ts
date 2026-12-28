import { execFile } from "node:child_process";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { promisify } from "node:util";
import { afterEach, beforeEach, describe, expect, it } from "vitest";

const root = join(import.meta.dirname, "..");
const compiler = join(dirname(createRequire(import.meta.url).resolve("typescript/package.json")), "bin", "tsc");

/** Runs the TypeScript compiler and returns what it reports: nothing when all is well. */
async function compile(...args: string[]): Promise<string> {
  try {
    await promisify(execFile)(process.execPath, [compiler, ...args], { cwd: root });
    return "";
  } catch (error) {
    const { stdout, message } = error as { stdout?: string; message: string };
    return stdout || message;
  }
}

describe("the package's type declarations", () => {
  let folder: string;

  // In the package's folder, so that the declarations find the types of mqtt as they do in an app.
  beforeEach(async () => {
    folder = await mkdtemp(join(root, "node_modules", ".declarations-"));
  });

  afterEach(async () => {
    await rm(folder, { recursive: true, force: true });
  });

  it("compile in an app whose lib is ES2020 and that checks the declarations of its libraries", async () => {
    expect(await compile("-p", "tsconfig.build.json", "--emitDeclarationOnly", "--outDir", folder)).toBe("");
    await writeFile(join(folder, "app.ts"), 'import { connect } from "./index.js";\n\nexport const client = connect({ url: "wss://example.com/mqtt" });\n');
    await writeFile(
      join(folder, "tsconfig.json"),
      JSON.stringify({
        compilerOptions: { target: "ES2020", lib: ["ES2020", "DOM"], module: "ESNext", moduleResolution: "Bundler", strict: true, skipLibCheck: false, types: [], noEmit: true },
        files: ["app.ts"],
      }),
    );

    expect(await compile("-p", folder)).toBe("");
  });
});
