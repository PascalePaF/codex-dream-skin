import test from "node:test";
import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const manager = join(dirname(fileURLToPath(import.meta.url)), "..", "app", "CodexDreamSkin.Manager");

function* sources(directory) {
  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    const path = join(directory, entry.name);
    if (entry.isDirectory() && !["bin", "obj"].includes(entry.name)) yield* sources(path);
    if (entry.isFile() && /\.(cs|xaml)$/.test(entry.name) && !entry.name.endsWith("SelfTest.cs")) yield path;
  }
}

test("the manager leaves sidebar scrolling and thumb rendering to the desktop client", () => {
  const files = [...sources(manager)];
  assert.ok(files.includes(join(manager, "NativeWallpaperHost.cs")));
  assert.ok(files.includes(join(manager, "ManagerWindow.xaml")));
  for (const file of files) {
    const source = readFileSync(file, "utf8");
    // Statusbar accessibility checks and the manager's own ScrollViewers remain independent.
    assert.doesNotMatch(source, /ScrollPattern|VerticalScrollPercent|VerticalViewSizeProperty/,
      `Unexpected UI Automation scroll sampling in ${file}`);
    assert.doesNotMatch(source, /ConversationScroll(Probe|Indicator|Visual|Layout|Check|Status)|SetConversationScroll|_themedScroll/,
      `Unexpected sidebar decoration in ${file}`);
    if (file !== join(manager, "Models.cs")) {
      assert.doesNotMatch(source, /ThemedConversationScroll/, `Legacy preference escaped migration in ${file}`);
    }
  }
});
