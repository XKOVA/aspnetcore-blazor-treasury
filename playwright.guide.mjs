import main, { fixture } from './playwright.config.mjs';

// A separate process and fresh preview sessions keep tour coverage independent.
const base = Number(new URL(main.use.baseURL).port);
const port = Number(process.env.E2E_TOUR_PORT ?? base + 100);
if (!Number.isInteger(port) || port < 1024 || port > 65535 || port === base)
  throw Error('Invalid E2E_TOUR_PORT');
export default {
  ...fixture(port, 'https://127.0.0.1:' + port),
  testIgnore: [],
  testMatch: '**/guide.spec.mjs',
  outputDir: 'test-results/tour',
};
