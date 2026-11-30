import { test, expect, expectNoConsoleErrors, loginAndOpenPluginPage } from './fixtures/api-mock';

test.describe('Tab Rendering', () => {
  test.beforeEach(async ({ page, mockApi }) => {
    const user = process.env.JF_USER;
    const pass = process.env.JF_PASS;
    if (!user || !pass) {
      test.skip('JF_USER/JF_PASS not set');
    }
    await mockApi();
    await loginAndOpenPluginPage(page);
  });

  const tabs = [
    { name: 'Settings', selector: '[data-tab="settings"]', check: '#RenameFolder1' },
    { name: 'Shows', selector: '[data-tab="shows"]', check: '#ShowsBody' },
    { name: 'Report', selector: '[data-tab="report"]', check: '#ReportBody' },
    { name: 'Sub Check', selector: '[data-tab="subcheck"]', check: '#SubCheckBody' },
    { name: 'Intros', selector: '[data-tab="intros"]', check: '#IntrosBody' },
    { name: 'Audit', selector: '[data-tab="audit"]', check: '#AuditDups' },
  ];

  for (const tab of tabs) {
    test(`renders ${tab.name} tab without console errors`, async ({ page }) => {
      const cleanup = await expectNoConsoleErrors(page);

      await page.click(`.epNavItem${tab.selector}`);
      await expect(page.locator(`.epTabPanel${tab.selector}`)).toBeVisible();
      await expect(page.locator(tab.check)).toBeVisible();

      cleanup();
    });
  }
});