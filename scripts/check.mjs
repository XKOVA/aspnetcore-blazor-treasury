// Run after locked restore, before generating public artifacts. Print paths only on failure.
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { readdirSync, readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";

const json = (path) => JSON.parse(readFileSync(path, "utf8"));
const fail = (path) => {
  throw new Error("Review " + path);
};
if (process.env.GITHUB_ACTIONS === "true" && !process.argv.includes("--signatures"))
  fail("required NuGet repository verification");
const components = [];
const assets = json("src/obj/project.assets.json");
const [root] = Object.keys(assets.packageFolders);
const seen = new Set();
for (const project of ["src", "tests"]) {
  for (const framework of Object.values(
    json(project + "/packages.lock.json").dependencies,
  )) {
    for (const [name, entry] of Object.entries(framework)) {
      if (entry.type === "Project") continue;
      const version = entry.resolved;
      const id = name.toLowerCase();
      const file = id + "." + version;
      if (
        !entry.contentHash ||
        !/^[a-z0-9.-]+$/.test(id) ||
        !/^[a-zA-Z0-9.+-]+$/.test(version)
      )
        fail(name);
      const dir = join(root, id, version);
      const sha = createHash("sha512")
        .update(readFileSync(join(dir, file + ".nupkg")))
        .digest("base64");
      // NuGet locks describe package content before repository signing. Check both hashes.
      if (
        sha !==
          readFileSync(join(dir, file + ".nupkg.sha512"), "utf8").trim() ||
        json(join(dir, ".nupkg.metadata")).contentHash !== entry.contentHash
      )
        fail(file);
      if (seen.has(file)) continue;
      seen.add(file);
      if (process.argv.includes("--signatures")) {
        const report = execFileSync(
          "dotnet",
          [
            "nuget",
            "verify",
            "--all",
            "--force-english-output",
            join(dir, file + ".nupkg"),
          ],
          { encoding: "utf8", timeout: 60000 },
        );
        if (
          !report
            .split(/\r?\n/)
            .includes("Content hash: " + entry.contentHash) ||
          !report.includes("Signature type: Repository") ||
          !report.includes("CN=NuGet.org Repository by Microsoft")
        )
          fail(file);
      }
      const spec = readFileSync(join(dir, id + ".nuspec"), "utf8");
      let license = /<license type="expression">([^<]+)<\/license>/.exec(
        spec,
      )?.[1];
      if (
        !license &&
        (id.startsWith("nethereum.") || id === "newtonsoft.json") &&
        readFileSync(join(dir, "LICENSE.md"), "utf8").includes(
          "The MIT License",
        )
      )
        license = "MIT";
      if (
        id === "microsoft.data.sqlclient.sni.runtime" &&
        readFileSync(join(dir, "LICENSE.txt"), "utf8").includes(
          "MICROSOFT.DATA.SQLCLIENT.SNI LIBRARY",
        )
      )
        license = "LicenseRef-Microsoft-SqlClient-SNI";
      if (
        !["MIT", "Apache-2.0", "LicenseRef-Microsoft-SqlClient-SNI"].includes(
          license,
        )
      )
        fail(file);
      components.push({
        name,
        version,
        license,
        integrity: "sha512-" + sha,
        source: "nuget",
      });
    }
  }
}
for (const [path, entry] of Object.entries(
  json("package-lock.json").packages,
)) {
  if (!path) continue;
  if (
    !entry.resolved?.startsWith("https://registry.npmjs.org/") ||
    !entry.integrity?.startsWith("sha512-") ||
    !["MPL-2.0", "MIT", "Apache-2.0"].includes(entry.license)
  )
    fail(path);
  components.push({
    name: path.split("node_modules/").at(-1),
    version: entry.version,
    integrity: entry.integrity,
    license: entry.license,
    source: "npm",
  });
}
function scan(path) {
  for (const entry of readdirSync(path, { withFileTypes: true })) {
    const item = join(path, entry.name);
    if (entry.isSymbolicLink()) fail(item);
    if (entry.isDirectory()) {
      if (
        ![
          ".git",
          "bin",
          "obj",
          "node_modules",
          "test-results",
          "playwright-report",
        ].includes(entry.name)
      )
        scan(item);
      continue;
    }
    if (
      /^(?:\.env(?:$|\.)|appsettings\..*\.json)|\.(?:pfx|key|pem|log|nupkg|bak|mdf|db)$/i.test(
        entry.name,
      )
    )
      fail(item);
    if (
      /(?:xkv_(?:test|live)_[\w-]{18,}|-----BEGIN [A-Z ]*PRIVATE KEY-----|Bearer\s+eyJ[\w-]{24,}|\/Users\/[^/\s]+\/|\.blackbox\/|(?:Password|ClientSecret)\s*=\s*[^; "'\x60\n]{16,})/i.test(
        readFileSync(item, "utf8"),
      )
    )
      fail(item);
  }
}
scan(".");
writeFileSync(
  "src/obj/dependencies.json",
  JSON.stringify(components, null, 2) + "\n",
);
console.log(
  components.length + " dependencies checked. Inventory saved under src/obj.",
);
