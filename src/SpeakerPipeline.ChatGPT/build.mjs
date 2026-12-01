import { copyFile, lstat, mkdir, readFile, readdir } from "node:fs/promises";

const manifest = JSON.parse(await readFile(".openai/hosting.json", "utf8"));
if (!manifest.project_id || manifest.capabilities?.length !== 1 || manifest.capabilities[0] !== "mcp"
    || manifest.r2 !== "BUCKET" || manifest.d1 !== null || manifest.static)
  throw new Error("Build the registered MCP Worker with its private BUCKET binding and d1 set to null.");
if (await lstat("drizzle").catch(error => { if (error.code !== "ENOENT") throw error; }))
  throw new Error("Unexpected Site migrations in the source checkout.");

// Sites packages the entire output directory. Refuse leftover or linked files before publishing.
const files = new Set(["dist/server/index.js", "dist/.openai/hosting.json"]);
const directories = new Set(["dist/server", "dist/.openai"]);
async function checkOutput(dir) {
  const info = await lstat(dir).catch(error => { if (error.code !== "ENOENT") throw error; });
  if (!info) return;
  if (!info.isDirectory()) throw new Error("Unexpected Site build output: " + dir);
  for (const entry of await readdir(dir, { withFileTypes: true })) {
    const path = dir + "/" + entry.name;
    if (entry.isDirectory() && directories.has(path)) await checkOutput(path);
    else if (!entry.isFile() || !files.has(path)) throw new Error("Unexpected Site build output: " + path);
  }
}
await checkOutput("dist");
await mkdir("dist/server", { recursive: true });
await mkdir("dist/.openai", { recursive: true });
await copyFile("worker.js", "dist/server/index.js");
await copyFile(".openai/hosting.json", "dist/.openai/hosting.json");
