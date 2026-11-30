import { test, expect } from './fixtures/api-mock';
import { loginAndOpenPluginPage } from './fixtures/api-mock';

test.describe('Import Config', () => {
  test.beforeEach(async ({ page, mockApi }) => {
    const user = process.env.JF_USER;
    const pass = process.env.JF_PASS;
    if (!user || !pass) {
      test.skip('JF_USER/JF_PASS not set');
    }
    await mockApi();
    await loginAndOpenPluginPage(page);
  });

  test('Import Config button uploads JSON and shows success', async ({ page }) => {
    // Go to Settings tab
    await page.click('.epNavItem[data-tab="settings"]');
    await expect(page.locator('.epTabPanel[data-tab="settings"]')).toBeVisible();

    // Create a minimal valid config JSON
    const configJson = JSON.stringify({
      version: '4.0.0.0',
      exportedAt: new Date().toISOString(),
      settings: {
        renameFolders: ['/media/Series'],
        convertFolders: ['/media/Series'],
        deleteOriginalsAfterConvert: true,
        convertUnusualAudioToAac: true,
        faststartOptimize: false,
        autoRepairNewMp4s: false,
        dropSignsSongs: true,
        dropGarbageSubs: true,
        pauseWhenPlayback: true,
        minFreeSpaceGb: 10,
        notifyWebhookUrl: '',
        introWindowMinutes: 4,
        introParallelism: 2,
        introMinDuration: 15,
        introMaxDuration: 120,
        detectOutros: false,
        outroWindowMinutes: 4,
      },
      showPreferences: [],
    });

    // Create a file input programmatically and trigger the import
    const fileChooserPromise = page.waitForEvent('filechooser');
    await page.click('#ImportConfigBtn');
    const fileChooser = await fileChooserPromise;

    // Create a temporary file with the config
    const buffer = Buffer.from(JSON.stringify(JSON.parse(configJson), null, 2));
    await fileChooser.setFiles({
      name: 'test-config.json',
      mimeType: 'application/json',
      buffer,
    });

    // Wait for import to complete (mock returns success immediately)
    await expect(page.locator('#ImportConfigBtn')).toHaveText(/Imported ✓/, { timeout: 10000 });
    await expect(page.locator('#ImportConfigBtn')).toHaveText('Import Config (JSON)', { timeout: 15000 });
  });
});