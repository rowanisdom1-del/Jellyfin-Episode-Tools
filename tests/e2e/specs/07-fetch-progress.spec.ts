import { test, expect } from './fixtures/api-mock';
import { loginAndOpenPluginPage } from './fixtures/api-mock';

test.describe('Fetch Progress Streaming', () => {
  test.beforeEach(async ({ page, mockApi }) => {
    const user = process.env.JF_USER;
    const pass = process.env.JF_PASS;
    if (!user || !pass) {
      test.skip('JF_USER/JF_PASS not set');
    }
    await mockApi();
    await loginAndOpenPluginPage(page);
    await page.click('.epNavItem[data-tab="subcheck"]');
    await expect(page.locator('.epTabPanel[data-tab="subcheck"]')).toBeVisible();
    await page.waitForLoadState('networkidle');
  });

  test('Fetch All Missing shows intermediate streaming progress', async ({ page }) => {
    // This test intercepts FetchSub to stream fake JSON-lines events
    // and verifies the UI shows intermediate progress

    // Count missing episodes first (mock data has some without SUBOK)
    const missingCount = await page.evaluate(() => {
      const rows = document.querySelectorAll('#SubCheckBody tr');
      let count = 0;
      rows.forEach(row => {
        const text = row.textContent || '';
        if (!text.includes('SUBOK') && !text.includes('SUBWARN') && !text.includes('SUBFIX')) {
          count++;
        }
      });
      return count;
    });

    if (missingCount === 0) {
      test.skip('No missing subtitle episodes in mock data');
      return;
    }

    // Accept the confirm dialog — without a handler Playwright auto-dismisses it,
    // which makes window.confirm return false and the fetch never starts.
    page.on('dialog', dialog => dialog.accept());

    // Click Fetch All Missing
    await page.click('#SubCheckFetchAllMissingBtn');
    await page.waitForSelector('text=Fetching 1/', { timeout: 5000 });

    // Verify progress text updates
    await expect(page.locator('#SubCheckFetchAllMissingBtn')).toHaveText(/Fetching \d+\/\d+/, { timeout: 5000 });

    // Wait for completion
    await expect(page.locator('#SubCheckFetchAllMissingBtn')).toHaveText('Fetch All Missing', { timeout: 30000 });
  });
});