// Run with: node --test scripts/check-doc-links.test.mjs
import assert from "node:assert/strict";
import { test } from "node:test";
import { anchorsOf, extractLinks, findBrokenLinks } from "./check-doc-links.mjs";

const check = (files) =>
  findBrokenLinks(Object.keys(files), (file) => files[file]).map(({ file, line, target }) => `${file}:${line} ${target}`);

test("reports a Markdown path that a deploy file recommends but does not exist (#94)", () => {
  const compose = "services:\n  api:\n    # read deploy/README.md before using this\n";
  assert.deepEqual(check({ "deploy/docker-compose.yml": compose }), ["deploy/docker-compose.yml:3 deploy/README.md"]);
  assert.deepEqual(check({ "deploy/docker-compose.yml": compose, "deploy/README.md": "# Deploy" }), []);
});

test("resolves relative links from the file that contains them", () => {
  assert.deepEqual(
    check({
      "README.md": "[ok](docs/a.md) [dir](docs/) [bad](docs/gone.md)",
      "docs/a.md": "[up](../README.md)\n![missing](img/x.png)\n[ref]: ../nope.md",
    }),
    ["README.md:1 docs/gone.md", "docs/a.md:2 img/x.png", "docs/a.md:3 ../nope.md"],
  );
});

test("is case-sensitive even when the file system is not", () => {
  assert.deepEqual(check({ "README.md": "[x](security.md)", "SECURITY.md": "" }), ["README.md:1 security.md"]);
});

test("checks headings, including repeated and accented ones", () => {
  assert.deepEqual([...anchorsOf("# A `b` & c\n## Límites\n## Límites\n```\n# no\n```")], ["a-b--c", "límites", "límites-1"]);
  assert.deepEqual(
    check({ "README.md": "[ok](#one) [bad](#two) [other](docs/a.md#nope)\n\n# One", "docs/a.md": "# Yes" }),
    ["README.md:1 #two", "README.md:1 docs/a.md#nope"],
  );
});

test("ignores external URLs, GitHub tabs and anything inside code", () => {
  const text = [
    "[w](https://example.com/x.md) [m](mailto:a@b.c) [i](../../issues) `[c](gone.md)`",
    "```md",
    "[f](gone.md)",
    "```",
    "<!-- [h](gone.md) -->",
  ].join("\n");
  assert.deepEqual(check({ "README.md": text }), []);
});

test("checks absolute links to this repository", () => {
  const url = "https://github.com/Authoritt/Aethra/blob/main/";
  assert.deepEqual(check({ "README.md": `[a](${url}LICENSE) [b](${url}GONE)`, LICENSE: "" }), [`README.md:1 ${url}GONE`]);
});

test("keeps line numbers and titles straight", () => {
  assert.deepEqual(extractLinks('\n\n[a](x.md "Title")'), [{ target: "x.md", line: 3 }]);
});
