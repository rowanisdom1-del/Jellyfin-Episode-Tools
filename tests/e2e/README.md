# Jellyfin Episode Tools — Playwright E2E Test Suite

End-to-end browser tests for the Jellyfin Episode Tools plugin UI. Tests are **hermetic**: all mutating API endpoints are intercepted and mocked; no real media files are touched.

## Quick Start

```bash
cd tests/e2e
npm ci
npx playwright test
```

## Required Environment Variables

| Variable | Description | Default |
|----------|-------------|---------|
| `JF_BASE_URL` | Jellyfin server URL | `http://100.93.16.21:8096` |
| `JF_USER` | Admin username | **Required** |
| `JF_PASS` | Admin password | **Required** |

Tests that require authentication will be skipped if `JF_USER`/`JF_PASS` are not set.

## Running Tests

```bash
# Run all tests
npx playwright test

# Run with headed browser (see the browser)
npx playwright test --headed

# Run specific test file
npx playwright test specs/01-login-flow.spec.ts

# Debug mode (opens Playwright inspector)
npx playwright test --debug
```

## Test Suite Overview

| Spec | Description |
|------|-------------|
| `01-login-flow.spec.ts` | Login to Jellyfin, open plugin config page, verify tabs |
| `02-tab-rendering.spec.ts` | Each of 6 tabs renders without console errors |
| `03-config-save.spec.ts` | Config save round-trip: change FetchLanguage, save, reload, assert persisted |
| `04-confirm-dialogs.spec.ts` | All 4 batch buttons open confirm dialog; accept & verify progress |
| `05-export-config.spec.ts` | Export Config button downloads valid JSON with required keys |
| `06-import-config.spec.ts` | Import Config button uploads JSON and shows success |
| `07-fetch-progress.spec.ts` | Fetch All Missing streams intermediate progress via mocked JSON-lines |
| `08-no-op-guard.spec.ts` | No real POST/DELETE calls escape mock interception |

## Hermeticity Guarantees

- **All mutating endpoints mocked**: `page.route` intercepts every plugin endpoint
- **No real media touched**: Tests use route interception; no actual files are read/written
- **Real-call guard**: Test 08 logs any unmocked POST/DELETE/PUT/PATCH to `/EpisodeTools/*` and fails if any escape
- **Read-only GET allowed**: Report/Shows/SubCheck/Audit endpoints return real data (safe)

## Adding New Tests

1. Create `specs/NN-new-feature.spec.ts`
2. Import from `./fixtures/api-mock` (provides `mockApi`, `loginAndOpenPluginPage`, `expectNoConsoleErrors`)
3. Add to `mockApi()` fixture any new endpoint mocks
4. Run `npx playwright test` to verify

## CI Integration

The suite runs in GitHub Actions with:
- `JF_BASE_URL`, `JF_USER`, `JF_PASS` from repository secrets
- `npx playwright test` as the test command
- HTML reporter artifact on failure

## Notes

- Playwright browsers are pre-installed at `%LOCALAPPDATA%\ms-playwright` (Windows) — no `playwright install` needed unless missing
- Tests are designed to run in parallel with `workers: 1` for stability
- Timeout: 120s per test, 30s per assertion