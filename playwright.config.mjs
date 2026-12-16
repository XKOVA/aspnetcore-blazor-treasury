import { defineConfig } from '@playwright/test';
const port = Number(process.env.E2E_PORT ?? 17445);
if (!Number.isInteger(port) || port < 1024 || port > 65535)
  throw Error('Invalid E2E_PORT');
const baseURL = 'https://127.0.0.1:' + port;
export const fixture = (port, baseURL) =>
  defineConfig({
    testDir: 'tests/browser',
    testIgnore: '**/guide.spec.mjs',
    workers: 1,
    retries: 0,
    reporter: 'list',
    use: {
      baseURL,
      ignoreHTTPSErrors: true,
      reducedMotion: 'reduce',
      trace: 'off',
      video: 'off',
    },
    webServer: {
      command: 'dotnet run --no-build --no-launch-profile --project src',
      env: { TREASURY_MODE: 'preview', TREASURY_PORT: String(port) },
      url: baseURL,
      ignoreHTTPSErrors: true,
      reuseExistingServer: false,
      timeout: 30000,
      stderr: 'pipe',
    },
  });
export default fixture(port, baseURL);
