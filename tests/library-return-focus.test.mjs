import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

// The "back from a game page lands on the same game" focus restore was removed
// on 2026-11-16 (it kept players from leaving the Library). What stays is the
// guard that TFS only switches Library tabs while the Library page is open.
const source = readFileSync(
  new URL("../src/SteamLoader.App/Assets/library-tabs.js", import.meta.url),
  "utf8",
).replace(/\r\n/g, "\n");

test("the return-to-last-game focus restore is gone completely", () => {
  for (const name of [
    "installLibraryReturnFocus",
    "restoreLibraryReturn",
    "rememberLibraryReturn",
    "cancelLibraryReturn",
    "findTileForApp",
    "getTileNavNode",
    "BTakeFocus",
    "state.returnFocus =",
  ]) {
    assert.ok(!source.includes(name), `${name} is still in library-tabs.js`);
  }
  // Copies injected by older TFS versions are still unhooked on update.
  assert.match(source, /previousState\?\.returnFocusUnlisten\?\.\(\);/);
  assert.match(source, /previousState\.returnFocusInputDetach\?\.\(\);/);
});

test("only the Library page counts as being in the Library", () => {
  const start = source.indexOf("  function getMainWindowHistory() {");
  const end = source.indexOf("\n  }\n", source.indexOf("  function isOnLibraryPage() {")) + 4;
  assert.ok(start > 0 && end > start, "page helpers not found");
  const history = { location: { pathname: "" }, listen() {} };
  const window = {
    SteamUIStore: { m_WindowStore: { GamepadUIMainWindowInstance: { m_history: history } } },
    opener: null,
  };
  const isOnLibraryPage = new Function(
    "window",
    `${source.slice(start, end)}\n  return isOnLibraryPage;`,
  )(window);
  for (const [path, expected] of [
    ["/library", true],
    ["/library/tab/AllGames", true],
    ["/library/home", false],
    ["/library/app/570", false],
    ["/library/app/570/achievements", false],
    ["/settings", false],
  ]) {
    history.location = { pathname: path };
    assert.equal(isOnLibraryPage(), expected, path);
  }
});

test("TFS tab switches are dropped once the player has left the Library", () => {
  assert.match(
    source,
    /const wrapped = function \(tabId, \.\.\.args\) \{[\s\S]{0,400}if \(!isOnLibraryPage\(\)\) \{\s*return undefined;/,
  );
  assert.match(
    source,
    /function navigateLibraryByDirection\(direction\) \{[\s\S]{0,300}!isOnLibraryPage\(\)/,
  );
  assert.match(
    source,
    /function activateFocusedLibraryTab\(\) \{[\s\S]{0,400}!isOnLibraryPage\(\)/,
  );
});
