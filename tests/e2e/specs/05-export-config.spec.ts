import fs from 'node:fs';
import { test, expect } from './fixtures/api-mock';
import { loginAndOpenPluginPage } from './fixtures/api-mock';

test.describe('Export Config', () => {
  test.beforeEach(async ({ page, mockApi }) => {
    const user = process.env.JF_USER;
    const pass = process.env.JF_PASS;
    if (!user || !pass) {
      test.skip('JF_USER/JF_PASS not set');
    }
    await mockApi();
    await loginAndOpenPluginPage(page);
  });

  test('Export Config button downloads valid JSON file', async ({ page }) => {
    // Go to Settings tab
    await page.click('.epNavItem[data-tab="settings"]');
    await expect(page.locator('.epTabPanel[data-tab="settings"]')).toBeVisible();

    // Intercept download
    const downloadPromise = page.waitForEvent('download');
    await page.click('#ExportConfigBtn');

    const download = await downloadPromise;
    expect(download.suggestedFilename()).toMatch(/^EpisodeTools-Config-\d{4}-\d{2}-\d{2}\.json$/);

    // Read and parse the downloaded file from disk
    const text = fs.readFileSync(await download.path(), 'utf-8');
    const parsed = JSON.parse(text);

    // Verify structure
    expect(parsed).toHaveProperty('version');
    expect(parsed).toHaveProperty('exportedAt');
    expect(parsed).toHaveProperty('settings');
    expect(parsed.settings).toHaveProperty('renameFolders');
    expect(parsed.settings).toHaveProperty('convertFolders');
    expect(parsed).toHaveProperty('showPreferences');
  });
});