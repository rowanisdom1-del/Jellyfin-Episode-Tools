import { test, expect } from './fixtures/api-mock';
import { loginAndOpenPluginPage } from './fixtures/api-mock';

test.describe('No-Op Guard: No Real Mutating Calls Escape Mocking', () => {
  test.beforeEach(async ({ page, mockApi }) => {
    const user = process.env.JF_USER;
    const pass = process.env.JF_PASS;
    if (!user || !pass) {
      test.skip('JF_USER/JF_PASS not set');
    }
    await mockApi();
    await loginAndOpenPluginPage(page);
  });

  test('no real POST/DELETE calls to EpisodeTools endpoints escape interception', async ({ page }) => {
    const realCalls: { url: string; method: string }[] = [];

    // Catch-all route to detect any unmocked calls to plugin endpoints
    await page.route('**/EpisodeTools/**', async (route) => {
      const request = route.request();
      if (['POST', 'DELETE', 'PUT', 'PATCH'].includes(request.method())) {
        realCalls.push({
          url: request.url(),
          method: request.method(),
        });
      }
      // Continue with mock if exists, otherwise let it through (will fail if unmocked)
      await route.continue();
    });

    // Perform various actions that should all be mocked
    await page.click('.epNavItem[data-tab="subcheck"]');
    await page.waitForLoadState('networkidle');

    // Click batch buttons (all mocked)
    await page.click('#SubCheckFixAllDefaultsBtn');
    await page.waitForTimeout(500);
    await page.keyboard.press('Enter'); // Accept confirm dialog

    await page.click('#SubCheckRepairAllMobileBtn');
    await page.waitForTimeout(500);
    await page.keyboard.press('Enter');

    await page.click('#SubCheckConvertAssToSrtBtn');
    await page.waitForTimeout(500);
    await page.keyboard.press('Enter');

    await page.click('#SubCheckFetchAllMissingBtn');
    await page.waitForTimeout(500);
    await page.keyboard.press('Enter');

    // Verify no real calls escaped
    expect(realCalls, `Real mutating calls escaped mocking: ${JSON.stringify(realCalls)}`).toHaveLength(0);
  });
});