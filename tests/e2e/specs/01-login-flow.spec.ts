import { test, expect, expectNoConsoleErrors, loginAndOpenPluginPage } from './fixtures/api-mock';

test.describe('Login Flow', () => {
  test('can login and open Episode Tools plugin config page', async ({ page, mockApi }) => {
    const cleanup = await expectNoConsoleErrors(page);
    await mockApi();
    await loginAndOpenPluginPage(page);

    // Wait for the config page to fully load - check for epNavItem elements
    await expect(page.locator('.epNavItem').first()).toBeVisible({ timeout: 30000 });

    // Verify all 6 tabs are present - they are buttons with data-tab attribute
    // (real data-tab values use no spaces: 'subcheck', verified in configPage.html)
    const tabNames = ['Settings', 'Shows', 'Report', 'Subcheck', 'Intros', 'Audit'];
    for (const name of tabNames) {
      await expect(page.locator(`.epNavItem[data-tab="${name.toLowerCase()}"]`).first()).toBeVisible({ timeout: 30000 });
    }

    cleanup();
  });
});