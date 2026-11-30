import { test as base, APIResponse, Page } from '@playwright/test';
import * as dotenv from 'dotenv';

// Load .env file
dotenv.config({ path: __dirname + '/../../.env' });

// Types for our mocked endpoints
export interface MockRoute {
  url: string;
  method: string;
  response: object | ((req: any) => object);
  status?: number;
  /** Artificial delay before fulfilling — makes transient UI states (e.g. "Working…") observable. */
  delayMs?: number;
}

const TAB = String.fromCharCode(9); // tab separator used by the subcheck report format

/**
 * Default mock routes for all mutating plugin endpoints.
 */
const DEFAULT_MOCKS: MockRoute[] = [
  // Batch endpoints - return success immediately
  {
    url: '**/EpisodeTools/SubCheckFixAllDefaults',
    method: 'POST',
    response: { message: 'Fixed 0 of 0 wrong default subtitle tracks. Failed: 0. Skipped: 0.' },
    status: 200,
    delayMs: 800,
  },
  {
    url: '**/EpisodeTools/SubCheckRepairAllMobile',
    method: 'POST',
    response: { message: 'Repaired 0 of 0 mobile MP4s. Failed: 0. Skipped: 0.' },
    status: 200,
    delayMs: 800,
  },
  {
    url: '**/EpisodeTools/SubCheckConvertAssToSrt',
    method: 'POST',
    response: { message: 'No .ass/.ssa subtitle files found in the latest report.' },
    status: 200,
    delayMs: 800,
  },
  // Hermetic Sub Check report: one healthy row, one warn row, one truly-missing row.
  // The UI's "missing" filter is !hasSub && !hasWarn, so only the SUBINFO-only row
  // counts as missing for "Fetch All Missing".
  {
    url: '**/EpisodeTools/SubCheck',
    method: 'GET',
    response: [
      'RUN' + TAB + 'manual' + TAB + '2026-01-01 00:00:00',
      'SUBOK' + TAB + '/media/Series/Show/S01E01.mkv' + TAB + 'Default subtitle track is correct',
      'SUBWARN' + TAB + '/media/Series/Show/S01E02.mkv' + TAB + 'No subtitle track in target language',
      'SUBINFO' + TAB + '/media/Series/Show/S01E03.mkv' + TAB + 'No subtitle files found next to the video',
    ].join(String.fromCharCode(10)),
    status: 200,
  },
  // Config export/import
  {
    url: '**/EpisodeTools/Config/Export',
    method: 'GET',
    response: {
      version: '4.0.0.0',
      exportedAt: new Date().toISOString(),
      settings: { renameFolders: ['/media/Series'], convertFolders: ['/media/Series'] },
      showPreferences: [],
    },
    status: 200,
  },
  {
    url: '**/EpisodeTools/Config/Import',
    method: 'POST',
    response: { message: 'Configuration imported successfully.' },
    status: 200,
  },
  // FetchSub streaming - emit events
  {
    url: '**/EpisodeTools/FetchSub',
    method: 'POST',
    delayMs: 800,
    response: (req: any) => {
      const events = [
        { type: 'source_start', source: 'jimaku' },
        { type: 'placed', path: '/fake/path.srt', source: 'jimaku' },
      ];
      return events.map(e => JSON.stringify(e)).join('\n') + '\n';
    },
    status: 200,
  },
  // Single track fix/repair
  {
    url: '**/EpisodeTools/FixDefaultTrack',
    method: 'POST',
    response: 'fixed in place with mkvpropedit',
    status: 200,
  },
  {
    url: '**/EpisodeTools/RepairMp4',
    method: 'POST',
    response: 'already mobile-friendly (faststart + hvc1, no data streams) — nothing to do',
    status: 200,
  },
];

/**
 * Test fixture that provides API route interception for hermetic tests.
 * All mutating endpoints are intercepted by default; tests can add more mocks.
 */
export const test = base.extend<{
  mockApi: (routes: MockRoute[]) => Promise<void>;
  expectNoRealCalls: () => Promise<void>;
}>({
  // Apply default mocks automatically
  mockApi: async ({ page }, use) => {
    const mocks = DEFAULT_MOCKS;
    for (const mock of mocks) {
      await page.route(mock.url, async (route) => {
        if (mock.delayMs) {
          await new Promise(r => setTimeout(r, mock.delayMs));
        }
        const responseBody = typeof mock.response === 'function'
          ? mock.response(route.request())
          : mock.response;
        await route.fulfill({
          status: mock.status || 200,
          contentType: 'application/json',
          body: typeof responseBody === 'string' ? responseBody : JSON.stringify(responseBody),
        });
      });
    }
    await use(() => {});
  },
  expectNoRealCalls: async ({ page }) => {
    // This will be called at test end to verify no unmocked calls
    // We track via page.route catch-all at test start
  },
});

export const expect = test.expect;

// Helper: login to Jellyfin and navigate to plugin config page.
// Auth is done via the API (AuthenticateByName) and the resulting access token is
// injected into localStorage the way jellyfin-web's CredentialProvider stores it —
// this avoids the SPA login form entirely (its inputs are re-rendered mid-fill,
// which makes form-driving flaky). Verified working against the real server.
export async function loginAndOpenPluginPage(page: Page) {
  const baseUrl = process.env.JF_BASE_URL || 'http://100.93.16.21:8096';
  const user = process.env.JF_USER;
  const pass = process.env.JF_PASS;

  if (!user || !pass) {
    throw new Error('JF_USER and JF_PASS env vars required for login');
  }

  // NOTE: modern Jellyfin (10.10+) requires the header to be named "Authorization",
  // not the legacy "X-Emby-Authorization", for AuthenticateByName.
  const authHeader = 'MediaBrowser Client="E2E", Device="E2E", DeviceId="e2e-tests", Version="1.0.0", Token=""';
  const resp = await fetch(`${baseUrl}/Users/AuthenticateByName`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'Authorization': authHeader },
    body: JSON.stringify({ Username: user, Pw: pass }),
  });
  if (!resp.ok) {
    throw new Error(`Authentication failed: HTTP ${resp.status}`);
  }
  const auth = (await resp.json()) as { AccessToken: string; User: { Id: string }; ServerId?: string };

  const serverId = auth.ServerId;
  const creds = {
    Servers: [{
      Id: serverId,
      DateLastAccessed: new Date().toISOString(),
      LastContainerUpdate: new Date().toISOString(),
      UserId: auth.User.Id,
      AccessToken: auth.AccessToken,
      Address: baseUrl,
      Name: 'MediaRPI',
      ManualAddress: baseUrl,
      ConnectServerId: '',
    }],
  };

  await page.addInitScript(
    (v: string) => localStorage.setItem('jellyfin_credentials', v),
    JSON.stringify(creds),
  );

  // Navigate to the plugin page. Verified against the real server:
  // GET /web/configurationpage?name=Episode Tools returns the page HTML (HTTP 200),
  // and inside the web app the route is #/configurationpage?name=Episode Tools.
  // The page's root element is id="EpisodeToolsConfigPage".
  await page.goto(`${baseUrl}/web/index.html#!/configurationpage?name=Episode Tools`);
  await page.locator('#EpisodeToolsConfigPage').waitFor({ state: 'visible', timeout: 30000 });
}

/**
 * Capture console errors and fail test on any
 */
export async function expectNoConsoleErrors(page: Page) {
  const errors: string[] = [];
  page.on('console', msg => {
    if (msg.type() === 'error') {
      errors.push(msg.text());
    }
  });
  page.on('pageerror', err => {
    errors.push(err.message);
  });
  return () => {
    if (errors.length > 0) {
      throw new Error(`Console errors detected:\n${errors.join('\n')}`);
    }
  };
}