import { test, expect } from './fixtures/api-mock';
import { loginAndOpenPluginPage } from './fixtures/api-mock';

test.describe('Confirm Dialogs (Batch Buttons)', () => {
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

  const batchButtons = [
    {
      name: 'Fix All Wrong Default Subs',
      id: 'SubCheckFixAllDefaultsBtn',
      confirmText: 'Fix ALL wrong default subtitle tracks',
    },
    {
      name: 'Repair All Mobile MP4s',
      id: 'SubCheckRepairAllMobileBtn',
      confirmText: 'Repair ALL mobile-repairable MP4s',
    },
    {
      name: 'Fetch All Missing',
      id: 'SubCheckFetchAllMissingBtn',
      confirmText: 'Fetch subtitles for ALL',
    },
    {
      name: 'Convert ASS subs to SRT',
      id: 'SubCheckConvertAssToSrtBtn',
      confirmText: 'Convert ALL .ass/.ssa subtitle files',
    },
  ];

  batchButtons.forEach(btn => {
    test(`"${btn.name}" opens confirm dialog with expected text`, async ({ page }) => {
      // Capture the dialog text instead of asserting inside the handler — if the
      // handler throws, Playwright silently auto-dismisses the dialog and the
      // button handler returns early, which looks exactly like a UI bug.
      let dialogText = '';
      page.once('dialog', async dialog => {
        dialogText = dialog.message();
        await dialog.accept();
      });

      // Click button
      await page.click(`#${btn.id}`);

      // The dialog must have fired (auto-dismiss would leave dialogText empty)
      await expect.poll(async () => dialogText, { timeout: 5000 }).toContain(btn.confirmText);

      // The mock endpoint answers after delayMs — the button shows "Working…" while
      // the request is in flight, then "Done ✓", then returns to its original label.
      await expect(page.locator(`#${btn.id}`)).toHaveText(btn.name, { timeout: 10000 });
    });
  });
});