import assert from "node:assert/strict";
import { mkdir, writeFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

// Run only against an isolated Companion with scripts/fixtures/investigations.lua
// imported through the CLI, after stopping the writer. Never point at player data.
const fixture = {
  total: 6,
  retail: 5,
  forever: 1,
  recentRetail: 4,
  recipe: "Artisan Potion",
  archived: "Archived Elixir",
  input: "Wild Mote",
  recipeId: 1230868,
  archivedAt: "2026-05-15",
  secondCharacterAt: "2026-11-07",
};
const asOf = new Date("2026-11-15T12:00:00.000Z");

function urlAt(base, route) {
  return new URL(route, base).href;
}

async function json(response, description) {
  assert.equal(response.status, 200, `${description}: HTTP ${response.status}`);
  return response.json();
}

async function preflight(base) {
  const headers = { Origin: base.origin, "X-Artisan-Logbook-Client": "web" };
  const status = await json(
    await fetch(urlAt(base, "/api/v1/status"), { headers }),
    "Companion status",
  );
  assert.equal(
    status.history?.craftCount,
    fixture.total,
    "Refusing to mutate data: use a fresh, isolated directory containing ONLY the imported C12 fixture (6 crafts).",
  );
  assert.deepEqual(
    status.history.gameContexts
      .map(({ context, craftCount }) => [context.project, craftCount])
      .sort((a, b) => a[0] - b[0]),
    [
      [1, fixture.retail],
      [18, fixture.forever],
    ],
    "The imported fixture needs five Retail crafts and one Forever craft.",
  );
  assert.equal(
    status.applicationState?.available,
    true,
    "Personal organization must be available.",
  );
  const contextIds = {};
  for (const context of ["retail", "forever"]) {
    const meta = await json(
      await fetch(urlAt(base, `/api/v1/games/${context}`), { headers }),
      `${context} context metadata`,
    );
    assert(meta.canonicalId && meta.routeAlias === context);
    contextIds[context] = meta.canonicalId;
    for (const collection of ["entity-preferences", "saved-investigations"]) {
      const body = await json(
        await fetch(urlAt(base, `/api/v1/games/${context}/${collection}`), {
          headers,
        }),
        `${context} ${collection}`,
      );
      assert.equal(
        body[
          collection === "entity-preferences" ? "preferences" : "investigations"
        ].length,
        0,
        "Refusing to mutate data: organization state must also be empty.",
      );
    }
  }
  const query = async (document, variables) => {
    const response = await fetch(urlAt(base, "/graphql"), {
      method: "POST",
      headers: { ...headers, "Content-Type": "application/json" },
      body: JSON.stringify({ query: document, variables }),
    });
    const body = await json(response, "C12 GraphQL fixture");
    assert.equal(
      body.errors,
      undefined,
      `GraphQL fixture preflight: ${JSON.stringify(body.errors)}`,
    );
    assert(body.data, "GraphQL fixture returned no data.");
    return body.data;
  };
  const catalog = `
    query C12FixtureCatalog($context: String!, $recent: CraftFilterInput!) {
      game(context: $context) {
        canonicalId
        characters(first: 100) { nodes { name id } }
        recipes(first: 20, search: "Artisan Potion") { nodes { id blizzardId name } }
        archived: recipes(first: 20, search: "Archived Elixir") { nodes { id name } }
        items(first: 20, search: "Wild Mote") { nodes { id name } }
      }
      all: analysis(context: $context) {
        attempts { attempts }
        supportsReturns
        inputMeasureLabel
      }
      recent: analysis(context: $context, filter: $recent) {
        attempts { attempts }
        recipes { nodes { name } }
      }
    }`;
  const recent = {
    from: new Date(asOf.getTime() - 30 * 86400000).toISOString(),
    to: asOf.toISOString(),
  };
  const retail = await query(catalog, { context: contextIds.retail, recent });
  const forever = await query(catalog, { context: contextIds.forever, recent });
  assert.equal(retail.all.attempts.attempts, String(fixture.retail));
  assert.equal(
    retail.recent.attempts.attempts,
    String(fixture.recentRetail),
    "Fixture's November 2026 crafts must be within 30 days of the fixed acceptance clock.",
  );
  assert.equal(forever.all.attempts.attempts, String(fixture.forever));
  assert.equal(retail.game.characters.nodes.length, 3);
  assert(retail.game.characters.nodes.some((node) => node.name === "Torren"));
  assert.equal(forever.game.characters.nodes.length, 1);
  assert.equal(
    retail.game.archived.nodes.length,
    1,
    "Archived recipe must remain searchable.",
  );
  assert(
    !retail.recent.recipes.nodes.some((node) => node.name === fixture.archived),
    "Archived recipe must be absent from the last 30 days.",
  );
  assert(
    new Date(fixture.archivedAt).getTime() < asOf.getTime() - 30 * 86400000,
  );
  assert.equal(retail.game.items.nodes.length, 1);
  assert.equal(forever.game.items.nodes.length, 1);
  const recipe = retail.game.recipes.nodes.find(
    (node) => node.blizzardId === fixture.recipeId,
  );
  const otherRecipe = forever.game.recipes.nodes.find(
    (node) => node.blizzardId === fixture.recipeId,
  );
  assert(
    recipe?.id && otherRecipe?.id && recipe.id !== otherRecipe.id,
    "Overlapping Blizzard recipe IDs must resolve to distinct opaque context identities.",
  );
  assert.equal(retail.all.supportsReturns, true);
  assert.equal(forever.all.supportsReturns, false);
  assert.match(
    forever.all.inputMeasureLabel,
    /attributed schematic requirements/i,
  );
  const configured = await query(
    `
    query C12FixtureConfigurations($context: String!, $filter: CraftFilterInput!) {
      analysis(context: $context, filter: $filter) {
        configurations { nodes { id evidenceAvailable } }
      }
    }`,
    { context: contextIds.retail, filter: { recipeId: recipe.id } },
  );
  assert(
    configured.analysis.configurations.nodes.length >= 2 &&
      configured.analysis.configurations.nodes.every(
        (node) => node.evidenceAvailable,
      ),
    "Import must preserve both recorded Retail configuration variants.",
  );
  return {
    recipeId: recipe.id,
    archivedId: retail.game.archived.nodes[0].id,
    otherRecipeId: otherRecipe.id,
    inputId: retail.game.items.nodes[0].id,
  };
}

function attachDiagnostics(page, base, diagnostics) {
  let navigation = 0;
  page.on("framenavigated", (frame) => {
    if (frame === page.mainFrame()) navigation++;
  });
  page.on("pageerror", (error) => diagnostics.pageErrors.push(error.message));
  page.on("console", (message) => {
    if (message.type() === "error")
      diagnostics.consoleErrors.push(message.text());
  });
  page.on("request", (request) => {
    if (new URL(request.url()).origin !== base.origin)
      diagnostics.remoteRequests.push(request.url());
  });
  page.on("requestfailed", (request) => {
    const failure = request.failure()?.errorText ?? "unknown error";
    if (!/ERR_ABORTED|NS_BINDING_ABORTED/.test(failure))
      diagnostics.networkErrors.push(
        `${request.method()} ${new URL(request.url()).pathname}: ${failure}`,
      );
  });
  page.on("response", (response) => {
    const pathname = new URL(response.url()).pathname;
    if (response.status() >= 400) {
      const expectedFailure = `${response.status()} ${pathname}`;
      const expectedFailureIndex =
        diagnostics.expectedApiFailuresPending.indexOf(expectedFailure);
      if (expectedFailureIndex >= 0) {
        diagnostics.expectedApiFailuresPending.splice(expectedFailureIndex, 1);
        diagnostics.expectedApiFailures.push(expectedFailure);
      } else if (
        diagnostics.expectedSyncUnavailable &&
        pathname === "/api/v1/synchronization" &&
        response.status() === 503
      )
        diagnostics.expectedApiFailures.push(
          `${response.status()} ${pathname}`,
        );
      else if (/^\/api\//.test(pathname) || pathname === "/graphql")
        diagnostics.networkErrors.push(`${response.status()} ${pathname}`);
    }
    if (pathname === "/graphql") {
      const observedNavigation = navigation;
      void response
        .json()
        .then((body) => {
          if (body.errors?.length)
            diagnostics.networkErrors.push(
              `GraphQL: ${JSON.stringify(body.errors)}`,
            );
        })
        .catch((error) => {
          if (
            /No resource with given identifier found|Response body is not available/.test(
              error.message,
            ) &&
            (page.isClosed() || navigation !== observedNavigation)
          ) {
            diagnostics.navigationAborts.push(
              "A GraphQL response body was discarded by completed navigation.",
            );
          } else
            diagnostics.networkErrors.push(
              `GraphQL response: ${error.message}`,
            );
        });
    }
  });
}

async function route(page, pathname, parameters = {}) {
  await page.waitForURL((value) => value.pathname === pathname, {
    timeout: 15000,
  });
  const current = new URL(page.url());
  for (const [key, value] of Object.entries(parameters))
    assert.equal(
      current.searchParams.get(key),
      value,
      `${key} in ${page.url()}`,
    );
  return current;
}

async function attempts(page, expected) {
  const count = page
    .locator("main .mantine-Card-root")
    .filter({ has: page.getByText("Completed attempts", { exact: true }) })
    .locator(".metric-value");
  await count.getByText(expected, { exact: true }).waitFor();
}

async function expectDisabled(locator, message) {
  await locator.waitFor();
  assert.equal(await locator.isDisabled(), true, message);
}

async function select(page, name, option) {
  await page.waitForLoadState("networkidle");
  const control = page.getByRole("combobox", { name, exact: true });
  await control.click();
  const listboxId = await control.getAttribute("aria-controls");
  assert(listboxId, `The ${name} control must expose its active listbox.`);
  const choice = page
    .locator(`#${listboxId}`)
    .getByRole("option", { name: option, exact: true });
  await choice.waitFor({ state: "visible" });
  const bounds = await choice.boundingBox();
  assert(bounds, `The ${option} option must be visible.`);
  await page.mouse.click(
    bounds.x + bounds.width / 2,
    bounds.y + bounds.height / 2,
  );
}

async function pollSynchronization(page) {
  await page.evaluate(() =>
    document.dispatchEvent(new Event("visibilitychange")),
  );
}

function outcomeRow(page) {
  return page
    .getByRole("table")
    .filter({
      has: page.getByRole("columnheader", { name: "Observed outcome" }),
    })
    .getByRole("row")
    .filter({
      has: page.getByRole("cell", { name: "Completed attempts", exact: true }),
    });
}

async function comparison(page, first, second) {
  const row = outcomeRow(page);
  await row
    .getByRole("cell")
    .nth(2)
    .getByText(second, { exact: true })
    .waitFor();
  await row
    .getByRole("cell")
    .nth(1)
    .getByText(first, { exact: true })
    .waitFor();
}

async function capture(page, output, label, width) {
  await page.setViewportSize({ width, height: 900 });
  await page.screenshot({
    path: path.join(
      output,
      `${width === 1440 ? "desktop" : "narrow"}-${label}.png`,
    ),
    fullPage: true,
  });
}

function synchronizationStatus(overrides = {}) {
  return {
    state: "Disabled",
    problem: null,
    enabled: false,
    provider: null,
    source: "Default",
    intervalSeconds: 300,
    targetBatchMebibytes: 8,
    preferences: null,
    overrides: { enabled: false, intervalSeconds: false },
    revision: "revision-1",
    configurationGeneration: 0,
    lastAttemptAt: null,
    lastSuccessAt: null,
    nextAttemptAt: null,
    consecutiveFailures: 0,
    attempts: 0,
    lastAttempt: null,
    progress: null,
    ...overrides,
  };
}

function oneDriveStatus(overrides = {}) {
  return {
    connection: "NotConnected",
    accessMode: null,
    signIn: null,
    ...overrides,
  };
}

async function mockSynchronizationApi(context, diagnostics) {
  let scenario = "disconnected";
  let revision = 1;
  let status = synchronizationStatus();
  let connection = oneDriveStatus();
  let signInTerminal;
  let nextSignInTerminal = "Succeeded";
  let forcedSignInConflict;
  const requests = [];
  const preferenceUpdates = [];
  let statusReads = 0;
  let connectionReads = 0;

  function setScenario(next) {
    scenario = next;
    revision = 1;
    signInTerminal = undefined;
    nextSignInTerminal = "Succeeded";
    forcedSignInConflict = undefined;
    const connected = [
      "connected",
      "running",
      "authentication-required",
      "backoff",
      "completed-with-issues",
      "unavailable",
    ].includes(scenario);
    connection = oneDriveStatus({
      connection: connected ? "Connected" : "NotConnected",
      accessMode: connected ? "AppFolder" : null,
      signIn:
        scenario === "authentication-required"
          ? {
              state: "Failed",
              startedAt: "2026-11-15T11:00:00.000Z",
              finishedAt: "2026-11-15T11:01:00.000Z",
              failure: {
                code: "authentication-failed",
                message: "The OneDrive session needs attention. Sign in again.",
              },
            }
          : scenario === "cancelled"
            ? {
                state: "Cancelled",
                startedAt: "2026-11-15T11:00:00.000Z",
                finishedAt: "2026-11-15T11:00:10.000Z",
                failure: null,
              }
            : null,
    });
    const state =
      scenario === "connected" || scenario === "unavailable"
        ? synchronizationStatus({
            state: "Waiting",
            enabled: true,
            provider: "OneDrive",
            source: "OneDriveConnection",
            nextAttemptAt: "2026-11-15T12:05:00.000Z",
          })
        : scenario === "running"
          ? synchronizationStatus({
              state: "Running",
              enabled: true,
              provider: "OneDrive",
              source: "OneDriveConnection",
            })
          : scenario === "authentication-required"
            ? synchronizationStatus({
                state: "AuthenticationRequired",
                problem: "AuthenticationRequired",
                enabled: true,
                provider: "OneDrive",
                source: "OneDriveConnection",
              })
            : scenario === "backoff"
              ? synchronizationStatus({
                  state: "Backoff",
                  problem: "Throttled",
                  enabled: true,
                  provider: "OneDrive",
                  source: "OneDriveConnection",
                  lastAttemptAt: "2026-11-15T11:55:00.000Z",
                  lastSuccessAt: "2026-11-15T10:00:00.000Z",
                  nextAttemptAt: "2026-11-15T12:10:00.000Z",
                  lastAttempt: {
                    outcome: "Failed",
                    publishedBatches: null,
                    publishedChanges: null,
                    importedBatches: null,
                    importedChanges: null,
                    blockedStreams: null,
                  },
                })
              : scenario === "completed-with-issues"
                ? synchronizationStatus({
                    state: "CompletedWithIssues",
                    problem: "RemoteRejected",
                    enabled: true,
                    provider: "OneDrive",
                    source: "OneDriveConnection",
                    lastAttemptAt: "2026-11-15T11:55:00.000Z",
                    lastSuccessAt: "2026-11-15T10:00:00.000Z",
                    lastAttempt: {
                      outcome: "CompletedWithIssues",
                      publishedBatches: 2,
                      publishedChanges: 12,
                      importedBatches: 1,
                      importedChanges: 3,
                      blockedStreams: 1,
                    },
                  })
                : synchronizationStatus();
    status = {
      ...state,
      revision: `revision-${revision}`,
      preferences: null,
    };
    diagnostics.expectedSyncUnavailable = scenario === "unavailable";
  }

  function setBusySignIn(code = "synchronization-busy") {
    forcedSignInConflict = code;
  }

  function setNextSignInTerminal(terminal) {
    nextSignInTerminal = terminal;
  }

  setScenario("disconnected");
  await context.route("**/api/v1/synchronization**", async (route) => {
    const request = route.request();
    const pathname = new URL(request.url()).pathname;
    const method = request.method();
    requests.push(`${method} ${pathname}`);
    const fulfill = (statusCode, body, contentType = "application/json") =>
      route.fulfill({
        status: statusCode,
        contentType,
        headers:
          statusCode === 202
            ? {
                Location: pathname.includes("sign-in")
                  ? "/api/v1/synchronization/onedrive"
                  : "/api/v1/synchronization",
              }
            : {},
        body: JSON.stringify(body),
      });

    if (
      diagnostics.expectedSyncUnavailable &&
      method === "GET" &&
      pathname === "/api/v1/synchronization"
    ) {
      await fulfill(
        503,
        {
          type: "about:blank",
          title: "Synchronization status unavailable",
          status: 503,
          code: "status-unavailable",
        },
        "application/problem+json",
      );
      return;
    }

    if (method === "GET" && pathname === "/api/v1/synchronization") {
      statusReads++;
      await fulfill(200, status);
      return;
    }
    if (method === "GET" && pathname === "/api/v1/synchronization/onedrive") {
      connectionReads++;
      const observed = structuredClone(connection);
      await fulfill(200, observed);
      if (connection.signIn?.state === "Running" && signInTerminal) {
        const terminal = signInTerminal;
        signInTerminal = undefined;
        const existingConnection = connection.connection;
        connection = oneDriveStatus({
          connection:
            terminal === "Succeeded" ? "Connected" : existingConnection,
          accessMode:
            terminal === "Succeeded"
              ? (connection.accessMode ?? "AppFolder")
              : connection.accessMode,
          signIn: {
            state: terminal,
            startedAt: "2026-11-15T11:00:00.000Z",
            finishedAt: "2026-11-15T11:00:10.000Z",
            failure:
              terminal === "Failed"
                ? {
                    code: "sign-in-timed-out",
                    message:
                      "Sign-in timed out. Start a new sign-in to try again.",
                  }
                : null,
          },
        });
        if (
          terminal === "Succeeded" &&
          (scenario === "first-connection" ||
            scenario === "first-connection-disabled")
        ) {
          const explicitlyDisabled = status.preferences?.enabled === false;
          status = {
            ...status,
            state: explicitlyDisabled ? "Disabled" : "Waiting",
            problem: null,
            enabled: !explicitlyDisabled,
            provider: "OneDrive",
            source: explicitlyDisabled ? "Saved" : "OneDriveConnection",
            nextAttemptAt: explicitlyDisabled
              ? null
              : "2026-11-15T12:05:00.000Z",
          };
        }
      }
      return;
    }
    if (method === "PUT" && pathname === "/api/v1/synchronization") {
      const body = request.postDataJSON();
      preferenceUpdates.push(structuredClone(body));
      if (body.revision !== status.revision) {
        diagnostics.expectedSettingsConflict = true;
        diagnostics.expectedApiFailuresPending.push(
          "409 /api/v1/synchronization",
        );
        await fulfill(409, {
          type: "about:blank",
          title: "Settings conflict",
          status: 409,
          code: "settings-conflict",
        });
        return;
      }
      revision++;
      status = {
        ...status,
        revision: `revision-${revision}`,
        state: body.enabled === false ? "Disabled" : status.state,
        nextAttemptAt: body.enabled === false ? null : status.nextAttemptAt,
        preferences: {
          enabled: body.enabled,
          provider: body.provider,
          intervalSeconds: body.intervalSeconds,
          targetBatchMebibytes: body.targetBatchMebibytes,
        },
        enabled: body.enabled ?? status.enabled,
        provider: body.provider ?? status.provider,
        intervalSeconds: body.intervalSeconds,
        targetBatchMebibytes: body.targetBatchMebibytes,
        source: "Saved",
      };
      await fulfill(200, status);
      return;
    }
    if (method === "POST" && pathname === "/api/v1/synchronization/run") {
      status = {
        ...status,
        state: "Waiting",
        problem: null,
        lastAttemptAt: null,
        lastAttempt: null,
        nextAttemptAt: "2026-11-15T12:05:00.000Z",
      };
      await fulfill(202, status);
      return;
    }
    if (
      method === "POST" &&
      pathname === "/api/v1/synchronization/onedrive/sign-in"
    ) {
      if (forcedSignInConflict || connection.signIn?.state === "Running") {
        const code = forcedSignInConflict ?? "sign-in-running";
        forcedSignInConflict = undefined;
        diagnostics.expectedBusyConflict = true;
        diagnostics.expectedApiFailuresPending.push(
          "409 /api/v1/synchronization/onedrive/sign-in",
        );
        await fulfill(409, {
          type: "about:blank",
          title: "Synchronization request is busy",
          status: 409,
          code,
        });
        return;
      }
      connection = oneDriveStatus({
        connection: connection.connection,
        accessMode: connection.accessMode,
        signIn: {
          state: "Running",
          startedAt: "2026-11-15T11:00:00.000Z",
          finishedAt: null,
          failure: null,
        },
      });
      signInTerminal =
        nextSignInTerminal === "pending"
          ? undefined
          : scenario === "failed"
            ? "Failed"
            : nextSignInTerminal;
      nextSignInTerminal = "Succeeded";
      await fulfill(202, connection);
      return;
    }
    if (
      method === "DELETE" &&
      pathname === "/api/v1/synchronization/onedrive/sign-in"
    ) {
      if (connection.signIn?.state !== "Running") {
        diagnostics.expectedBusyConflict = true;
        await fulfill(409, {
          type: "about:blank",
          title: "No OneDrive sign-in is in progress",
          status: 409,
          code: "sign-in-not-running",
        });
        return;
      }
      signInTerminal = "Cancelled";
      await fulfill(202, connection);
      return;
    }
    if (
      method === "DELETE" &&
      pathname === "/api/v1/synchronization/onedrive"
    ) {
      connection = oneDriveStatus();
      status = {
        ...status,
        state: "ConfigurationRequired",
        problem: "ConfigurationRequired",
        enabled: false,
        provider: "OneDrive",
        preferences: status.preferences
          ? {
              ...status.preferences,
              enabled:
                status.preferences.enabled === true &&
                status.preferences.provider === "OneDrive"
                  ? null
                  : status.preferences.enabled,
            }
          : null,
        source: status.preferences ? "Saved" : "Default",
        nextAttemptAt: null,
        configurationGeneration: status.configurationGeneration + 1,
      };
      scenario = "disconnected";
      await fulfill(200, connection);
      return;
    }
    await fulfill(404, {
      title: `Unhandled mock route: ${method} ${pathname}`,
    });
  });

  return {
    setScenario,
    setBusySignIn,
    setNextSignInTerminal,
    requests,
    preferenceUpdates,
    readCounts: () => ({ status: statusReads, connection: connectionReads }),
  };
}

async function synchronizationJourneys(
  base,
  page,
  output,
  synchronization,
  diagnostics,
  mark,
  browser,
) {
  mark("synchronization settings use only mocked C11 status and mutations");
  await page.setViewportSize({ width: 1440, height: 900 });
  synchronization.setScenario("first-connection");
  await page.goto(urlAt(base, "/companion"));
  await page.getByRole("heading", { name: "Synchronization" }).waitFor();
  await page.getByRole("heading", { name: "Import history" }).waitFor();
  await page.getByText("NotConnected", { exact: true }).waitFor();
  assert.equal(
    synchronization.requests.filter((request) =>
      request.endsWith("/onedrive/sign-in"),
    ).length,
    0,
    "Passive status reads must never start OneDrive sign-in.",
  );
  const settingsUrl = page.url();
  await page
    .getByRole("button", { name: "Connect OneDrive", exact: true })
    .click();
  await page.getByText("Waiting for browser sign-in").waitFor();
  await pollSynchronization(page);
  await page.getByText(/Latest sign-in: succeeded/).waitFor();
  await page.getByText("Connected", { exact: true }).waitFor();
  await page.getByText(/Effective now: On · destination OneDrive/).waitFor();
  assert.equal(
    page.url(),
    settingsUrl,
    "Sign-in completion must arrive through polling without navigation or reload.",
  );
  await page.getByText(/Access mode: App folder/).waitFor();
  await page.getByRole("button", { name: "Synchronize now" }).click();
  await page.getByText(/does not mean synchronization has completed/).waitFor();

  for (const scheme of ["light", "dark"]) {
    if (
      (await page.locator("html").getAttribute("data-mantine-color-scheme")) !==
      scheme
    )
      await page.getByRole("button", { name: "Light / dark" }).click();
    await capture(page, output, `synchronization-${scheme}`, 1440);
  }
  await capture(page, output, "synchronization-narrow", 390);
  assert(
    await page.evaluate(
      () => document.documentElement.scrollWidth <= window.innerWidth + 1,
    ),
    "Synchronization settings must fit a narrow viewport.",
  );
  await page.setViewportSize({ width: 1440, height: 900 });

  mark("two tabs preserve draft revisions through real HTTP 409 conflict");
  const secondTab = await page.context().newPage();
  await secondTab.clock.setFixedTime(asOf);
  attachDiagnostics(secondTab, base, diagnostics);
  await secondTab.goto(urlAt(base, "/companion"));
  await secondTab.getByRole("heading", { name: "Synchronization" }).waitFor();
  await select(page, "Synchronization interval", "Every 15 minutes");
  await select(secondTab, "Automatic synchronization preference", "Off");
  await secondTab
    .getByRole("button", { name: "Save synchronization preferences" })
    .click();
  await secondTab.getByText(/Preferences saved/).waitFor();
  assert.equal(synchronization.preferenceUpdates[0].revision, "revision-1");

  const draftSave = page.getByRole("button", {
    name: "Save synchronization preferences",
  });
  await draftSave.click();
  await page.bringToFront();
  await page.getByText(/Preferences changed outside this page/).waitFor();
  await page.getByText(/Your draft was kept and was not retried/).waitFor();
  await page.getByText(/Your draft is preserved/).waitFor();
  await expectDisabled(
    draftSave,
    "Saving an unreconciled draft must be disabled after an external update.",
  );
  await page
    .getByRole("combobox", { name: "Synchronization interval" })
    .waitFor();
  assert.equal(
    await page
      .getByRole("combobox", { name: "Synchronization interval" })
      .inputValue(),
    "Every 15 minutes",
    "The stale tab must retain its unsaved interval draft.",
  );
  assert.equal(
    synchronization.preferenceUpdates.length,
    2,
    "A 409 must not trigger an automatic retry.",
  );
  assert.equal(synchronization.preferenceUpdates[1].revision, "revision-1");
  await page.getByRole("button", { name: "Keep my changes" }).click();
  await draftSave.click();
  await page.getByText(/Preferences saved/).waitFor();
  assert.equal(synchronization.preferenceUpdates[2].revision, "revision-2");
  assert.equal(diagnostics.expectedSettingsConflict, true);
  await secondTab.close();

  mark("new connection preserves an explicit saved disable");
  const disabledContext = await browser.newContext({
    viewport: { width: 1440, height: 900 },
  });
  const disabledSynchronization = await mockSynchronizationApi(
    disabledContext,
    diagnostics,
  );
  disabledSynchronization.setScenario("first-connection");
  const disabledPage = await disabledContext.newPage();
  await disabledPage.clock.setFixedTime(asOf);
  attachDiagnostics(disabledPage, base, diagnostics);
  await disabledPage.goto(urlAt(base, "/companion"));
  await disabledPage
    .getByRole("heading", { name: "Synchronization" })
    .waitFor();
  await select(disabledPage, "Automatic synchronization preference", "Off");
  await disabledPage
    .getByRole("button", { name: "Save synchronization preferences" })
    .click();
  await disabledPage.getByText(/Preferences saved/).waitFor();
  await disabledPage
    .getByRole("button", { name: "Connect OneDrive", exact: true })
    .click();
  await disabledPage.getByText("Waiting for browser sign-in").waitFor();
  await pollSynchronization(disabledPage);
  await disabledPage.getByText(/Latest sign-in: succeeded/).waitFor();
  await disabledPage.getByText("Connected", { exact: true }).waitFor();
  await disabledPage
    .getByText(/Effective now: Off · destination OneDrive/)
    .waitFor();
  assert.equal(disabledSynchronization.preferenceUpdates[0].enabled, false);
  await disabledContext.close();

  mark("same-account reauthentication can be cancelled without disconnecting");
  synchronization.setScenario("connected");
  await pollSynchronization(page);
  await page.getByText("Connected", { exact: true }).waitFor();
  await page
    .getByText(
      /Reauthentication is limited to the currently connected Microsoft account/,
    )
    .waitFor();
  synchronization.setBusySignIn();
  await page.getByRole("button", { name: "Sign in again" }).click();
  await page.getByText(/Another synchronization operation is active/).waitFor();
  synchronization.setNextSignInTerminal("pending");
  await page.getByRole("button", { name: "Sign in again" }).click();
  await page.getByText("Waiting for browser sign-in").waitFor();
  await page.getByText("Connected", { exact: true }).waitFor();
  await page.getByRole("button", { name: "Cancel sign-in" }).click();
  await page.getByText(/Sign-in cancellation was requested/).waitFor();
  await pollSynchronization(page);
  await page.getByText(/Latest sign-in: cancelled/).waitFor();
  await page.getByText("Connected", { exact: true }).waitFor();

  await page.getByRole("button", { name: "Disconnect OneDrive" }).click();
  const disconnectDialog = page.getByRole("dialog");
  await disconnectDialog
    .getByText(/Local history, remote history, synchronization checkpoints/)
    .waitFor();
  await disconnectDialog
    .getByRole("button", { name: "Confirm disconnect" })
    .click();
  await page.getByText(/Microsoft consent was not revoked/).waitFor();
  await page.getByText("NotConnected", { exact: true }).waitFor();
  await page.getByText("Setup needed", { exact: true }).waitFor();
  await page.getByText(/Effective now: Off · destination OneDrive/).waitFor();
  assert.equal(diagnostics.expectedBusyConflict, true);
  assert(
    diagnostics.expectedApiFailures.includes("409 /api/v1/synchronization"),
    "The two-tab stale save must exercise a real mocked HTTP 409.",
  );
  assert(
    diagnostics.expectedApiFailures.includes(
      "409 /api/v1/synchronization/onedrive/sign-in",
    ),
    "The authentication journey must exercise a busy response.",
  );

  await synchronization.setScenario("running");
  await page.reload();
  await page.getByText("Synchronizing", { exact: true }).waitFor();
  await expectDisabled(
    page.getByRole("button", { name: "Synchronize now" }),
    "Do not request a second cycle while one is already running.",
  );
  await expectDisabled(
    page.getByRole("button", { name: "Disconnect OneDrive" }),
    "Connection changes must wait for an active cycle.",
  );
  await page.getByRole("heading", { name: "History collection" }).waitFor();
  await page.goto(urlAt(base, "/retail/activity?period=all"));
  await attempts(page, "5");
  await page.goto(urlAt(base, "/companion"));

  await synchronization.setScenario("authentication-required");
  await page.reload();
  await page.getByText("Sign-in required", { exact: true }).waitFor();
  await page.getByRole("button", { name: "Sign in again" }).waitFor();

  await synchronization.setScenario("failed");
  await page.reload();
  await page
    .getByRole("button", { name: "Connect OneDrive", exact: true })
    .click();
  await page.getByText("OneDrive sign-in failed").waitFor();
  await page.getByText(/Sign-in timed out/).waitFor();

  await synchronization.setScenario("backoff");
  await page.reload();
  await page.getByText("Retry scheduled", { exact: true }).waitFor();
  await page.getByText("Destination requested a delay").waitFor();
  await page.getByText(/Next allowed attempt:/).waitFor();

  await synchronization.setScenario("completed-with-issues");
  await page.reload();
  await page.getByText("Completed with issues", { exact: true }).waitFor();
  await page.getByText("Most recent completed cycle had issues").waitFor();
  await page.getByText("Not yet observed").waitFor();

  await synchronization.setScenario("unavailable");
  await page.reload();
  await page
    .getByText("Synchronization status unavailable", { exact: true })
    .waitFor();
  await page.getByRole("heading", { name: "History collection" }).waitFor();
  await page.getByRole("heading", { name: "Import history" }).waitFor();
  assert(
    diagnostics.expectedApiFailures.includes("503 /api/v1/synchronization"),
    "The unavailable-state journey must exercise the mocked 503 response.",
  );
}

async function run(base, output, synchronizationOnly) {
  const ids = await preflight(base);
  await mkdir(output, { recursive: true });
  const diagnostics = {
    navigationAborts: [],
    pageErrors: [],
    consoleErrors: [],
    networkErrors: [],
    expectedApiFailures: [],
    expectedApiFailuresPending: [],
    remoteRequests: [],
    steps: [],
    manualFollowUp: [
      "Stop the isolated writer, reimport the same fixture, restart Companion, and verify canonical craft totals, saved definitions and preference revisions remain stable.",
      "With a separate isolated data directory, simulate unavailable application state and failed history reads; check errors, retry, preserved URL scope and no loss of unsaved edits.",
      "Review narrow screenshots for table scrolling, shell navigation and keyboard/screen-reader usability; screenshots are not an accessibility audit.",
    ],
  };
  const browser = await chromium.launch();
  const context = await browser.newContext({
    viewport: { width: 1440, height: 900 },
  });
  const page = await context.newPage();
  await page.clock.setFixedTime(asOf);
  attachDiagnostics(page, base, diagnostics);
  const synchronization = await mockSynchronizationApi(context, diagnostics);
  let step = "open Activity";
  try {
    const mark = (name) => {
      step = name;
      diagnostics.steps.push(name);
      console.log(`C12: ${name}`);
    };
    if (synchronizationOnly) {
      await synchronizationJourneys(
        base,
        page,
        output,
        synchronization,
        diagnostics,
        mark,
        browser,
      );
      assert.deepEqual(diagnostics.pageErrors, [], "Uncaught browser errors");
      assert.deepEqual(
        diagnostics.networkErrors,
        [],
        "Backend/API requests must succeed",
      );
      assert.deepEqual(
        diagnostics.remoteRequests,
        [],
        "The app must not load remote dependencies",
      );
      console.log("C12 synchronization browser acceptance passed.");
      return;
    }
    mark("open real Retail activity");
    assert.equal(
      (await page.goto(urlAt(base, "/retail/activity?period=all"))).status(),
      200,
    );
    await route(page, "/retail/activity", { period: "all" });
    await attempts(page, "5");
    mark("journal shell wraps without overlap in both themes");
    for (const scheme of ["light", "dark"]) {
      if (
        (await page
          .locator("html")
          .getAttribute("data-mantine-color-scheme")) !== scheme
      )
        await page.getByRole("button", { name: "Light / dark" }).click();
      const textContrast = await page.evaluate(() => {
        function luminance(color) {
          const channels = color
            .match(/[\d.]+/g)
            .slice(0, 3)
            .map(Number)
            .map((value) => {
              const channel = value / 255;
              return channel <= 0.04045
                ? channel / 12.92
                : ((channel + 0.055) / 1.055) ** 2.4;
            });
          return (
            channels[0] * 0.2126 + channels[1] * 0.7152 + channels[2] * 0.0722
          );
        }
        function ratio(foreground, background) {
          const values = [luminance(foreground), luminance(background)].sort(
            (a, b) => b - a,
          );
          return (values[0] + 0.05) / (values[1] + 0.05);
        }
        const eyebrow = document.querySelector(".eyebrow");
        const navigation = document.querySelector(".mantine-AppShell-navbar");
        const hint = [...navigation.querySelectorAll("p")].find((element) =>
          element.textContent.includes("Pin recipes to keep"),
        );
        return {
          eyebrow: ratio(
            getComputedStyle(eyebrow).color,
            getComputedStyle(document.body).backgroundColor,
          ),
          navigationHint: ratio(
            getComputedStyle(hint).color,
            getComputedStyle(navigation).backgroundColor,
          ),
        };
      });
      for (const [label, ratio] of Object.entries(textContrast))
        assert(
          ratio >= 4.5,
          `${scheme} ${label} contrast must meet 4.5:1 (actual ${ratio})`,
        );
      for (const width of [390, 768, 1280, 1440]) {
        await page.setViewportSize({ width, height: 900 });
        await page.evaluate(() => window.scrollTo(0, 0));
        await page.waitForTimeout(100);
        const header = await page
          .locator(".mantine-AppShell-header")
          .boundingBox();
        const heading = await page
          .getByRole("heading", { name: "Overview", exact: true })
          .boundingBox();
        assert(
          header && heading && heading.y >= header.y + header.height,
          `${scheme} ${width}px header must not overlap Overview`,
        );
        assert(
          await page.evaluate(
            () => document.documentElement.scrollWidth <= window.innerWidth + 1,
          ),
          `${scheme} ${width}px must not overflow the viewport`,
        );
        if (width >= 1280)
          assert(
            await page.evaluate(
              () => document.documentElement.scrollHeight < 2200,
            ),
            "Overview must be bounded, not a wall of reports",
          );
        await page.screenshot({
          path: path.join(output, `journal-${scheme}-${width}.png`),
          fullPage: true,
        });
      }
    }
    await page.getByRole("button", { name: "Light / dark" }).click();
    await capture(page, output, "activity", 1440);
    await capture(page, output, "activity", 760);
    await page.setViewportSize({ width: 1440, height: 900 });

    mark(
      "last 30 days excludes the old recipe, but context-wide search finds it",
    );
    await select(page, "Period", "Last 30 days");
    await route(page, "/retail/activity", { period: "30" });
    await attempts(page, "4");
    assert.equal(
      await page
        .getByRole("main")
        .getByRole("link", { name: fixture.archived })
        .count(),
      0,
    );
    await page
      .getByRole("textbox", { name: /Search recipes and items in Retail/i })
      .fill(fixture.archived);
    const archived = page
      .getByRole("region", { name: "Search results" })
      .getByRole("link", { name: "Recipe Archived Elixir", exact: true });
    await archived.waitFor();
    assert.equal(
      new URL(await archived.getAttribute("href"), base).searchParams.get(
        "period",
      ),
      "all",
    );
    await archived.click();
    await page
      .getByRole("heading", { name: fixture.archived, exact: true })
      .waitFor();
    await route(page, `/retail/recipes/${encodeURIComponent(ids.archivedId)}`, {
      period: "all",
    });
    await page.getByRole("tab", { name: "Statistics", exact: true }).click();
    await outcomeRow(page)
      .getByRole("cell")
      .nth(1)
      .getByText("1", { exact: true })
      .waitFor();
    await page.goBack();
    await route(page, "/retail/activity", { period: "30" });
    await attempts(page, "4");

    mark("URL scope follows overview → recipe → item → crafts, with history");
    await select(page, "Period", "Last 90 days");
    await route(page, "/retail/activity", { period: "90" });
    await attempts(page, "4");
    const recipeLink = page
      .getByRole("main")
      .getByRole("link", { name: fixture.recipe, exact: true })
      .first();
    const opened = context.waitForEvent("page");
    await recipeLink.click({ modifiers: ["Control"] });
    const linkTab = await opened;
    attachDiagnostics(linkTab, base, diagnostics);
    await route(
      linkTab,
      `/retail/recipes/${encodeURIComponent(ids.recipeId)}`,
      {
        period: "90",
      },
    );
    assert.equal(
      new URL(page.url()).pathname,
      "/retail/activity",
      "Opening a link in another tab must not navigate the original tab.",
    );
    await linkTab.waitForLoadState("networkidle");
    await linkTab.close();
    await recipeLink.click();
    await route(page, `/retail/recipes/${encodeURIComponent(ids.recipeId)}`, {
      period: "90",
    });
    await page
      .getByRole("heading", { name: fixture.recipe, exact: true })
      .waitFor();
    await select(page, "Period", "Last 30 days");
    const recipeUrl = await route(
      page,
      `/retail/recipes/${encodeURIComponent(ids.recipeId)}`,
      { period: "30" },
    );
    await page.getByRole("tab", { name: "Statistics", exact: true }).click();
    await outcomeRow(page)
      .getByRole("cell")
      .nth(1)
      .getByText("3", { exact: true })
      .waitFor();
    await page.getByRole("tab", { name: "Overview", exact: true }).click();
    await capture(page, output, "recipe", 1440);
    await capture(page, output, "recipe", 760);
    await page.setViewportSize({ width: 1440, height: 900 });
    await page
      .getByRole("heading", { name: "Actual output items" })
      .locator("..")
      .getByRole("link", { name: fixture.recipe, exact: true })
      .click();
    await page
      .getByRole("heading", { name: fixture.recipe, exact: true })
      .waitFor();
    const outputCard = page.locator("main .mantine-Card-root").filter({
      has: page.getByRole("heading", { name: "Actual output", exact: true }),
    });
    await outputCard.getByText("3 matching attempts").waitFor();
    await capture(page, output, "output-item", 1440);
    await page.goBack();
    await route(page, recipeUrl.pathname, { period: "30" });
    await page.getByRole("tab", { name: "Reagents", exact: true }).click();
    await page
      .getByRole("main")
      .getByRole("link", { name: fixture.input, exact: true })
      .first()
      .click();
    const itemUrl = await route(
      page,
      `/retail/items/${encodeURIComponent(ids.inputId)}`,
      { period: "30" },
    );
    await page
      .getByRole("heading", { name: fixture.input, exact: true })
      .waitFor();
    await page
      .getByRole("heading", { name: "Gross allocated inputs", level: 2 })
      .waitFor();
    await capture(page, output, "item", 1440);
    await capture(page, output, "item", 760);
    await page.setViewportSize({ width: 1440, height: 900 });
    const inputCard = page.locator("main .mantine-Card-root").filter({
      has: page.getByRole("heading", {
        name: "Gross allocated inputs",
        level: 2,
      }),
    });
    await inputCard.getByText("9", { exact: true }).waitFor();
    await inputCard
      .getByRole("link", { name: "Inspect contributing crafts" })
      .click();
    const craftsUrl = await route(page, "/retail/crafts", {
      period: "30",
      input: ids.inputId,
    });
    await page.getByRole("heading", { name: "Logbook", exact: true }).waitFor();
    await page
      .getByRole("link", { name: fixture.recipe, exact: true })
      .first()
      .waitFor();
    await capture(page, output, "crafts", 1440);
    await page.locator("main a:has(time)").first().click();
    await page.getByRole("heading", { name: "Completed craft" }).waitFor();
    await page.getByRole("tab", { name: "Ingredients", exact: true }).click();
    await page.getByRole("heading", { name: "Reagents and returns" }).waitFor();
    await page.getByRole("tab", { name: "Configuration", exact: true }).click();
    await page
      .getByRole("heading", { name: "Recorded setup evidence" })
      .waitFor();
    await capture(page, output, "craft-evidence", 1440);
    await page.goBack();
    await route(page, craftsUrl.pathname, { period: "30", input: ids.inputId });
    for (const expected of [
      itemUrl,
      recipeUrl,
      new URL(urlAt(base, "/retail/activity?period=90")),
    ]) {
      await page.goBack();
      await route(page, expected.pathname, {
        period: expected.searchParams.get("period"),
      });
      assert.equal(
        page.url(),
        expected.href,
        "Back must restore the exact scoped URL.",
      );
    }
    for (const expected of [recipeUrl, itemUrl, craftsUrl]) {
      await page.goForward();
      await route(page, expected.pathname, { period: "30" });
      assert.equal(
        page.url(),
        expected.href,
        "Forward must restore the exact scoped URL.",
      );
    }
    await page.goBack();
    await page.goBack();
    await route(page, recipeUrl.pathname, { period: "30" });

    mark(
      "independent comparison, character, period and recorded configuration",
    );
    await page
      .getByRole("tab", { name: "Compare setups", exact: true })
      .click();
    await select(page, "What would you like to compare?", "Custom populations");
    await page
      .getByRole("button", { name: "Compare setups", exact: true })
      .click();
    await page
      .getByRole("button", {
        name: "Advanced · independent population filters",
      })
      .click();
    await select(page, "Population B Period", "Fixed dates");
    await page
      .getByLabel("Population B From", { exact: true })
      .fill(fixture.secondCharacterAt);
    await page
      .getByLabel("Population B Through", { exact: true })
      .fill(fixture.secondCharacterAt);
    await page.getByRole("button", { name: "Apply dates" }).click();
    await page.waitForURL((value) => value.searchParams.has("bto"));
    await page
      .getByRole("button", {
        name: "Advanced · independent population filters",
      })
      .click();
    await select(page, "Population B Character", "Torren");
    await route(page, recipeUrl.pathname, {
      period: "30",
      compare: "1",
      bperiod: "fixed",
      bfrom: fixture.secondCharacterAt,
      bto: fixture.secondCharacterAt,
    });
    await comparison(page, "3", "1");
    await page
      .getByRole("button", { name: "Inspect recorded setup variants" })
      .click();
    await page
      .getByRole("heading", { name: "Recorded configurations" })
      .waitFor();
    await page
      .getByRole("button", { name: "More filters", exact: true })
      .click();
    const variant = page.getByRole("combobox", {
      name: "Recorded setup",
      exact: true,
    });
    await variant.click();
    await page
      // The fixture's two Retail setups differ by skill; the skill-120 setup has two of A's attempts.
      .getByRole("option", { name: /Recorded setup .* · skill 120/ })
      .click();
    assert(new URL(page.url()).searchParams.has("configuration"));
    await comparison(page, "2", "1");
    await capture(page, output, "comparison", 1440);
    await capture(page, output, "comparison", 760);
    await page.setViewportSize({ width: 1440, height: 900 });

    mark("pin, hide and restore preserve factual totals");
    await page.getByRole("button", { name: "Pin", exact: true }).click();
    await page.getByRole("button", { name: "Unpin", exact: true }).waitFor();
    await page.getByRole("button", { name: "Hide", exact: true }).click();
    await page.getByRole("button", { name: "Reveal", exact: true }).waitFor();
    const comparisonUrl = page.url();
    await page.goto(urlAt(base, "/retail/activity?period=30"));
    await attempts(page, "4");
    assert.equal(
      await page
        .getByRole("main")
        .locator('a[href*="/recipes/"]')
        .filter({ hasText: fixture.recipe })
        .count(),
      0,
    );
    await page.goto(urlAt(base, "/retail/library"));
    await page.getByRole("heading", { name: "Library", exact: true }).waitFor();
    await page.getByText(/Hidden · Pinned/).waitFor();
    await capture(page, output, "library", 1440);
    await capture(page, output, "library", 760);
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.getByRole("button", { name: "Reveal", exact: true }).click();
    await page.getByRole("button", { name: "Unpin", exact: true }).click();
    await page.getByText("No pins or hidden items.").waitFor();
    await page.goto(comparisonUrl);
    await comparison(page, "2", "1");

    mark(
      "explicitly save, reopen, edit without saving, fork, then save revisions",
    );
    const name = `C12 browser ${Date.now()}`;
    const copyName = `${name} copy`;
    await page
      .getByRole("button", { name: "Save this investigation", exact: true })
      .click();
    await page.getByRole("textbox", { name: "Investigation name" }).fill(name);
    await page.getByRole("button", { name: "Save investigation" }).click();
    await page.waitForURL(
      (value) =>
        value.searchParams.has("saved") && value.searchParams.has("revision"),
    );
    const savedUrl = new URL(page.url());
    const originalId = savedUrl.searchParams.get("saved");
    assert.equal(savedUrl.searchParams.get("revision"), "1");
    await page.goto(urlAt(base, "/retail/library"));
    await page.getByRole("link", { name, exact: true }).click();
    await page.waitForURL(
      (value) =>
        value.pathname === recipeUrl.pathname &&
        value.searchParams.get("saved") === originalId,
    );
    await comparison(page, "2", "1");
    const copiedUrl = page.url();
    await page.reload();
    await comparison(page, "2", "1");
    const secondTab = await context.newPage();
    await secondTab.clock.setFixedTime(asOf);
    attachDiagnostics(secondTab, base, diagnostics);
    await secondTab.goto(copiedUrl);
    await comparison(secondTab, "2", "1");
    await secondTab.goto(urlAt(base, "/forever/activity?period=all"));
    await attempts(secondTab, "1");
    assert.equal(
      page.url(),
      copiedUrl,
      "Changing game in another tab must not change this tab's URL.",
    );
    await secondTab.waitForLoadState("networkidle");
    await secondTab.close();
    const independent = await browser.newContext({
      viewport: { width: 760, height: 900 },
    });
    const freshTab = await independent.newPage();
    await freshTab.clock.setFixedTime(asOf);
    attachDiagnostics(freshTab, base, diagnostics);
    await freshTab.goto(copiedUrl);
    await comparison(freshTab, "2", "1");
    await freshTab.waitForLoadState("networkidle");
    await independent.close();

    await page
      .getByRole("button", { name: "Save / update investigation", exact: true })
      .click();
    await page
      .getByRole("textbox", { name: "Investigation name" })
      .fill(copyName);
    await page.getByRole("button", { name: "Save as copy" }).click();
    await page.waitForURL(
      (value) =>
        value.searchParams.get("saved") !== originalId &&
        value.searchParams.has("saved"),
    );
    const copyId = new URL(page.url()).searchParams.get("saved");
    assert.equal(new URL(page.url()).searchParams.get("revision"), "1");
    await select(page, "Period", "All history");
    await route(page, recipeUrl.pathname, {
      period: "all",
      saved: copyId,
      revision: "1",
      bperiod: "fixed",
    });
    const beforeSave = await json(
      await fetch(urlAt(base, `/api/v1/saved-investigations/${copyId}`), {
        headers: { Origin: base.origin, "X-Artisan-Logbook-Client": "web" },
      }),
      "Unchanged saved definition",
    );
    assert.equal(
      beforeSave.revision,
      1,
      "Editing a scope must not implicitly save.",
    );
    assert.equal(beforeSave.definition.scope.period, "30");
    await page
      .getByRole("button", { name: "Save / update investigation", exact: true })
      .click();
    await page.getByRole("button", { name: "Save changes" }).click();
    await page.waitForURL(
      (value) => value.searchParams.get("revision") === "2",
    );
    await page.reload();
    await route(page, recipeUrl.pathname, { period: "all", revision: "2" });
    await comparison(page, "2", "1");
    await page.goto(urlAt(base, "/retail/library"));
    await page.getByRole("link", { name, exact: true }).waitFor();
    await page.getByRole("link", { name: copyName, exact: true }).waitFor();
    await capture(page, output, "saved-library", 1440);
    for (const savedName of [copyName, name]) {
      const savedRow = page
        .getByRole("link", { name: savedName, exact: true })
        .locator("..");
      await savedRow
        .getByRole("button", { name: "Delete", exact: true })
        .click();
      await savedRow.getByRole("button", { name: "Confirm delete" }).click();
      await page
        .getByRole("link", { name: savedName, exact: true })
        .waitFor({ state: "detached" });
    }
    await page.getByText("No saved investigations yet.").waitFor();

    mark(
      "Forever keeps overlapping IDs separate and labels unsupported metrics",
    );
    await page.goto(urlAt(base, "/forever/activity?period=all"));
    await attempts(page, "1");
    await page
      .getByRole("heading", { name: "Attributed schematic requirements" })
      .waitFor();
    await page.getByRole("button", { name: "More filters" }).click();
    assert.equal(
      await page.getByRole("combobox", { name: "Got back reagent" }).count(),
      0,
    );
    assert.equal(
      await page.getByRole("textbox", { name: "Buff active" }).count(),
      0,
    );
    assert.equal(
      await page.getByRole("heading", { name: "Returned materials" }).count(),
      0,
    );
    await page
      .getByRole("main")
      .getByRole("link", { name: fixture.recipe, exact: true })
      .first()
      .click();
    await route(
      page,
      `/forever/recipes/${encodeURIComponent(ids.otherRecipeId)}`,
      { period: "all" },
    );
    await page
      .getByRole("heading", { name: fixture.recipe, exact: true })
      .waitFor();
    await capture(page, output, "forever-recipe", 1440);
    await capture(page, output, "forever-recipe", 760);
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.getByRole("tab", { name: "Reagents", exact: true }).click();
    await page
      .getByRole("main")
      .getByRole("link", { name: fixture.input, exact: true })
      .first()
      .click();
    await page
      .getByRole("heading", { name: "Attributed schematic requirements" })
      .waitFor();
    await page
      .getByText(
        /Inputs are attributed schematic requirements, not measured consumption/,
      )
      .waitFor();
    assert.equal(
      await page.getByRole("heading", { name: "Recorded returns" }).count(),
      0,
    );
    await capture(page, output, "forever-item", 760);

    mark("global Companion management retains the analytical context");
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto(urlAt(base, "/companion"));
    await page.getByRole("heading", { name: "Import history" }).waitFor();
    await page
      .getByText("No import has happened in this Companion session.")
      .waitFor();
    await page.getByText("Investigating Forever").waitFor();
    await capture(page, output, "companion", 1440);
    await capture(page, output, "companion", 760);
    await page.setViewportSize({ width: 1440, height: 900 });
    await expectDisabled(
      page.getByRole("button", { name: "Import now" }),
      "Manual import must remain unavailable without a discovered source.",
    );
    await page
      .getByText(/No SavedVariables sources found in active installations/)
      .waitFor();

    await synchronizationJourneys(
      base,
      page,
      output,
      synchronization,
      diagnostics,
      mark,
      browser,
    );

    assert.deepEqual(diagnostics.pageErrors, [], "Uncaught browser errors");
    assert.deepEqual(
      diagnostics.networkErrors,
      [],
      "Backend/API requests must succeed",
    );
    assert.deepEqual(
      diagnostics.remoteRequests,
      [],
      "The app must not load remote dependencies",
    );
    console.log("C12 browser acceptance passed.");
  } catch (error) {
    diagnostics.failure = `${step}: ${error.stack ?? error}`;
    await page
      .screenshot({ path: path.join(output, "failure.png"), fullPage: true })
      .catch(() => {});
    throw error;
  } finally {
    await writeFile(
      path.join(output, "diagnostics.json"),
      `${JSON.stringify(diagnostics, null, 2)}\n`,
    );
    await browser.close();
  }
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  assert(
    process.argv.length === 4 ||
      (process.argv.length === 5 &&
        process.argv[4] === "--synchronization-only"),
    "Usage: node scripts/c12-browser.mjs http://127.0.0.1:5173 .artifacts/c12-browser [--synchronization-only]",
  );
  const base = new URL(process.argv[2]);
  assert.equal(base.protocol, "http:");
  assert(
    ["127.0.0.1", "localhost"].includes(base.hostname),
    "Only a loopback, isolated Companion is permitted.",
  );
  assert.equal(base.pathname, "/");
  const output = path.resolve(process.argv[3]);
  assert(
    !/^\/(?:tmp|var\/tmp)(?:\/|$)/.test(output),
    "Do not write screenshots to temporary directories.",
  );
  await run(base, output, process.argv[4] === "--synchronization-only");
}
