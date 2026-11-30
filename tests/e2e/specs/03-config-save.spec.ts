import { test, expect } from './fixtures/api-mock';
import { loginAndOpenPluginPage } from './fixtures/api-mock';

test.describe('Config Save', () => {
  test.beforeEach(async ({ page, mockApi }) => {
    const user = process.env.JF_USER;
    const pass = process.env.JF_PASS;
    if (!user || !pass) {
      test.skip('JF_USER/JF_PASS not set');
    }
    await mockApi();
    await loginAndOpenPluginPage(page);
  });

  // Hermetic by design: the save POST is intercepted, so the real server config is
  // never touched. The payload assertion proves the UI handler collects the field
  // correctly; persistence is covered server-side by the raw-string config tests.
  test('Settings save submits FetchLanguage in the payload', async ({ page }) => {
    await page.click('.epNavItem[data-tab="settings"]');
    await expect(page.locator('.epTabPanel[data-tab="settings"]')).toBeVisible();

    const captured: string[] = [];
    await page.route('**/Plugins/059e3874-fa20-4af9-af24-8d26823840d9/Configuration', async (route) => {
      // The SAME url serves GET (read config) and POST (save) — only capture the POST,
      // let the GET through so the UI still reads its real configuration.
      if (route.request().method() !== 'POST') {
        await route.fallback();
        return;
      }
      captured.push(route.request().postData() || '');
      await route.fulfill({ status: 204 });
    });

    const fetchLangInput = page.locator('#FetchLanguage');
    await expect(fetchLangInput).toBeVisible();
    const testValue = 'xx';
    await fetchLangInput.fill(testValue);
    await expect(fetchLangInput).toHaveValue(testValue);

    await page.click('#EpisodeToolsConfigForm button[type="submit"]');

    // The save handler reads config via getPluginConfiguration (real GET) then posts
    // the merged object — allow the roundtrip a moment, then assert the payload.
    await expect.poll(async () => captured.length, { timeout: 15000 }).toBeGreaterThan(0);
    expect(captured[0]).toContain(testValue);

    // Restore the original value so the page state is untouched
    const originalValue = 'en';
    await fetchLangInput.fill(originalValue);
    await page.click('#EpisodeToolsConfigForm button[type="submit"]');
  });
});
