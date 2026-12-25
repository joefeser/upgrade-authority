import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { cpSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const source = fileURLToPath(new URL("..", import.meta.url));
for (const scenario of ["missing", "empty", "files only", "one valid fixture"]) {
  test("fixture discovery: " + scenario, t => {
    // Exercise URL decoding too: the space and literal %20 must stay distinct.
    const root = mkdtempSync(join(tmpdir(), "ua fixtures %20-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    for (const path of ["tools/validate-fixtures.mjs", "tools/templates.mjs", "tools/canonicalize-goldens.mjs",
      "docs/contracts/examples/dependency-graph.v0.example.json"]) {
      cpSync(join(source, path), join(root, path));
    }
    const fixtures = join(root, "fixtures");
    if (scenario !== "missing") mkdirSync(fixtures);
    if (scenario === "files only") writeFileSync(join(fixtures, "MANIFEST.md"), "No cases");
    if (scenario === "one valid fixture") {
      cpSync(join(source, "fixtures", "F-case"), join(fixtures, "F-case"), { recursive: true });
    }
    const run = spawnSync(process.execPath, ["tools/validate-fixtures.mjs"], { cwd: root, encoding: "utf8" });
    assert.ifError(run.error);
    const output = run.stdout + run.stderr;
    if (scenario === "one valid fixture") {
      assert.equal(run.status, 0, output);
      assert.match(output, /ALL GOLDENS PASS .*\(1\)/);
    } else {
      assert.equal(run.status, 1, output);
      assert.doesNotMatch(output, /ALL GOLDENS PASS/);
      assert.match(output, scenario === "missing" ? /ENOENT/ : /no fixture directories/);
    }
  });
}
