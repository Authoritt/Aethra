#!/usr/bin/env node
// Fails when repository documentation points at a file or heading that does not exist (#94).
//
//   node scripts/check-doc-links.mjs
//
// Checks, without touching the network:
//   1. Relative links, images and reference definitions in every Markdown file, including the
//      #heading part when the target is Markdown.
//   2. Links written as https://github.com/Authoritt/Aethra/{blob,tree}/main/<path>.
//   3. Markdown paths mentioned in plain text (comments) by the deploy files and workflows, which
//      is how docker-compose.yml came to recommend a deploy/README that was never written.
//
// Paths are compared against `git ls-files`, so a wrong-case link fails on Windows and macOS too.
import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const REPO_URL = /^https:\/\/github\.com\/Authoritt\/Aethra\/(?:blob|tree)\/main\/([^?#]+)(#.*)?$/i;
// GitHub resolves these from a README to the project's own tabs; they are not files.
const GITHUB_TABS = /^(?:\.\.\/)+(?:issues|discussions|security|pulls|releases|actions)(?:\/|$)/;
const MENTIONS_IN = /^(?:deploy\/|\.github\/workflows\/)(?!.*\.md$)/;
const MENTION = /(?<![\w./:-])((?:[\w.-]+\/)+[\w.-]+\.md)\b/g;

/** Blanks out fenced blocks, inline code and comments, keeping line numbers intact. */
export function stripCode(markdown) {
  let fence = null;
  const lines = markdown.split(/\r?\n/).map((line) => {
    const marker = line.match(/^\s*(?:>\s*)*(`{3,}|~{3,})/)?.[1];
    if (fence) {
      if (marker && marker[0] === fence[0] && marker.length >= fence.length) fence = null;
      return "";
    }
    if (marker) {
      fence = marker;
      return "";
    }
    return line;
  });
  return lines
    .join("\n")
    .replace(/<!--[\s\S]*?-->/g, (c) => c.replace(/[^\n]/g, " "))
    .replace(/(`+)(?!`)[^\n]*?[^`\n]\1(?!`)/g, (c) => " ".repeat(c.length));
}

/** Link targets with their 1-based line. */
export function extractLinks(markdown) {
  const links = [];
  stripCode(markdown).split("\n").forEach((line, index) => {
    const add = (target) => links.push({ target: target.replace(/^<|>$/g, ""), line: index + 1 });
    for (const m of line.matchAll(/\]\(\s*(<[^>]*>|[^\s()]*(?:\([^\s()]*\)[^\s()]*)*)(?:\s+["'(][^)]*)?\s*\)/g)) add(m[1]);
    const definition = line.match(/^\s{0,3}\[(?!\^)[^\]]+\]:\s*(<[^>]*>|\S+)/);
    if (definition) add(definition[1]);
    for (const m of line.matchAll(/<(?:a|img)\b[^>]*?\b(?:href|src)="([^"]*)"/gi)) add(m[1]);
  });
  return links;
}

/** Anchors GitHub generates for a document, plus explicit id/name attributes. */
export function anchorsOf(markdown) {
  const anchors = new Set();
  const seen = new Map();
  let fence = null;
  for (const line of markdown.split(/\r?\n/)) {
    const marker = line.match(/^\s*(`{3,}|~{3,})/)?.[1];
    if (marker) {
      if (!fence) fence = marker;
      else if (marker[0] === fence[0] && marker.length >= fence.length) fence = null;
      continue;
    }
    if (fence) continue;
    for (const m of line.matchAll(/<[a-z][^>]*?\b(?:id|name)="([^"]+)"/gi)) anchors.add(m[1].toLowerCase());
    const heading = line.match(/^ {0,3}#{1,6}\s+(.*?)(?:\s+#+)?\s*$/)?.[1];
    if (heading === undefined) continue;
    const slug = heading
      .replace(/!?\[([^\]]*)\]\([^)]*\)/g, "$1")
      .replace(/<[^>]+>/g, "")
      .toLowerCase()
      .replace(/[^\p{L}\p{M}\p{N}\p{Pc}\- ]/gu, "")
      .replace(/ /g, "-");
    const count = seen.get(slug) ?? 0;
    seen.set(slug, count + 1);
    anchors.add(count === 0 ? slug : `${slug}-${count}`);
  }
  return anchors;
}

/**
 * @param {string[]} files repository paths, "/"-separated
 * @param {(file: string) => string} read
 * @returns {{file: string, line: number, target: string, reason: string}[]}
 */
export function findBrokenLinks(files, read) {
  const known = new Set(files);
  for (const file of files) {
    for (let dir = path.posix.dirname(file); dir !== "."; dir = path.posix.dirname(dir)) known.add(dir);
  }
  known.add(".");
  const anchorCache = new Map();
  const broken = [];

  const check = (file, line, target) => {
    const onGitHub = target.match(REPO_URL);
    if (!onGitHub && (/^[a-z][a-z\d+.-]*:/i.test(target) || target.startsWith("//") || GITHUB_TABS.test(target))) return;

    const [rawPath, hash = ""] = onGitHub ? [onGitHub[1], onGitHub[2]?.slice(1)] : target.split(/#(.*)/s);
    let decoded;
    let anchor;
    try {
      decoded = decodeURIComponent(rawPath.split("?")[0]);
      anchor = decodeURIComponent(hash).toLowerCase();
    } catch {
      broken.push({ file, line, target, reason: "malformed URL encoding" });
      return;
    }
    const base = onGitHub || decoded.startsWith("/") ? "." : path.posix.dirname(file);
    const resolved = decoded === ""
      ? file
      : path.posix.normalize(path.posix.join(base, decoded)).replace(/(.)\/$/, "$1");
    if (!known.has(resolved)) {
      broken.push({ file, line, target, reason: `${resolved} does not exist` });
      return;
    }
    if (anchor && resolved.endsWith(".md")) {
      if (!anchorCache.has(resolved)) anchorCache.set(resolved, anchorsOf(read(resolved)));
      if (!anchorCache.get(resolved).has(anchor)) {
        broken.push({ file, line, target, reason: `no heading #${anchor} in ${resolved}` });
      }
    }
  };

  for (const file of files) {
    if (file.endsWith(".md")) {
      for (const { target, line } of extractLinks(read(file))) check(file, line, target);
    } else if (MENTIONS_IN.test(file)) {
      read(file).split(/\r?\n/).forEach((text, index) => {
        for (const [, mention] of text.matchAll(MENTION)) {
          if (!known.has(mention)) {
            broken.push({ file, line: index + 1, target: mention, reason: `${mention} does not exist` });
          }
        }
      });
    }
  }
  return broken;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
  const files = execFileSync("git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard"], {
    cwd: root,
    encoding: "utf8",
    maxBuffer: 64 * 1024 * 1024,
  }).split("\0").filter(Boolean);
  const broken = findBrokenLinks([...new Set(files)], (file) => readFileSync(path.join(root, file), "utf8"));
  for (const { file, line, target, reason } of broken) {
    console.error(`${file}:${line}: ${target} — ${reason}`);
    if (process.env.GITHUB_ACTIONS) console.log(`::error file=${file},line=${line}::Broken link ${target}: ${reason}`);
  }
  if (broken.length > 0) {
    console.error(`\n${broken.length} broken documentation link(s).`);
    process.exit(1);
  }
  console.log(`Documentation links OK (${files.filter((f) => f.endsWith(".md")).length} Markdown files).`);
}
