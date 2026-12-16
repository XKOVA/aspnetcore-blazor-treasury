import { test, expect } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import path from 'node:path';

const steps = [
  'login',
  'draft',
  'ownerA',
  'sign',
  'ownerB',
  'sign',
  'operator',
  'execute',
  'read',
  'receipt',
  'finish',
];
const roles = { ownerA: 'Owner A', ownerB: 'Owner B', operator: 'Operator' };

for (const width of [375, 1320])
  test(
    'guided preview hands off each action and verifies the receipt at ' + width,
    async ({ page }) => {
      test.setTimeout(90000);
      page.setDefaultTimeout(6000);
      await page.setViewportSize({ width, height: 700 });
      const posts = [];
      const errors = [];
      page.on('pageerror', (e) => errors.push(e.message));
      page.on('request', (r) => {
        if (r.method() === 'POST' && new URL(r.url()).pathname === '/wallet')
          posts.push(r.url());
      });
      await page.goto('/');
      const licenses = await page.request.get('/guide-notices.txt');
      expect(licenses.ok()).toBe(true);
      expect(await licenses.text()).toContain('@tourkit/react 0.2.0');
      const button = (name) => page.getByRole('button', { name, exact: true });
      const card = page.locator('.guide-card');
      const checkBounds = async () => {
        await expect
          .poll(async () =>
            card.evaluate((node) => {
              const r = node.getBoundingClientRect();
              return (
                r.x >= 0 &&
                r.y >= 0 &&
                r.right <= innerWidth + 1 &&
                r.bottom <= innerHeight + 1
              );
            }),
          )
          .toBe(true);
      };
      await button('Start Guided Tour').click();
      await expect(card).toHaveAttribute('data-chapter', 'login');
      await page.keyboard.press('ArrowRight');
      await expect(button('Back')).toBeVisible();
      await checkBounds();
      await button('Back').click();
      await button('Pause Tour').click();
      await expect(card).toHaveCount(0);
      await expect(button('Resume Tour')).toBeFocused();
      await button('Resume Tour').click();
      await expect(card).toBeVisible();
      await page.keyboard.press('Escape');
      await expect(card).toHaveCount(0);
      await button('Resume Tour').click();
      expect(posts).toHaveLength(0);
      for (const step of steps) {
        await expect(card).toHaveAttribute('data-chapter', step);
        const count = posts.length;
        await button('Next').click();
        await checkBounds();
        if (step === 'login') {
          const result = await new AxeBuilder({ page })
            .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa'])
            .analyze();
          expect(
            result.violations.map((v) => [v.id, v.nodes.map((n) => n.target)]),
          ).toEqual([]);
          if (process.env.PREVIEW_SCREENSHOTS)
            await page.screenshot({
              path: path.resolve(
                process.env.PREVIEW_SCREENSHOTS,
                'tour-' + width + '.png',
              ),
            });
        }
        const finish = step === 'finish';
        if (finish) {
          await expect(page.locator('dialog[open] .guide-card')).toBeVisible();
          await button('Pause Tour').click();
          await expect(page.locator('dialog[open]')).toBeVisible();
          await expect(button('Resume Tour')).toBeFocused();
          await button('Resume Tour').click();
          await expect(button('Finish Tour')).toBeVisible();
        }
        await button(finish ? 'Finish Tour' : 'Try This Step').click();
        await expect(card).toHaveCount(0);
        const id = {
          ownerA: '#actor',
          ownerB: '#actor',
          sign: 'sign',
          clear: 'clear',
          login: 'login',
          draft: 'draft',
          operator: '#actor',
          execute: 'execute',
          read: 'read',
          receipt: 'receipt',
          finish: 'close',
        }[step];
        const target = page.locator(
          id === '#actor' ? id : '[data-tour-id="' + id + '"]',
        );
        await expect(target).toBeFocused();
        expect(posts).toHaveLength(count);
        // Only this user gesture performs a task. No mutation callback is passed to the guide.
        if (roles[step]) await target.selectOption({ label: roles[step] });
        else await target.click();
      }
      await expect(page.locator('dialog[open]')).toHaveCount(0);
      await expect(button('Start Guided Tour')).toBeVisible();
      expect(errors).toEqual([]);
    },
  );

test('start from a saved task, retain inputs and report a missing control', async ({
  page,
}) => {
  page.setDefaultTimeout(6000);
  const button = (name) => page.getByRole('button', { name, exact: true });
  await page.goto('/');
  await page.locator('[data-tour-id="login"]').click();

  const stage = 'draft';
  const card = page.locator('.guide-card');
  await expect(page.locator('main')).toHaveAttribute('data-chapter', stage);
  await page.reload();
  await expect(page.locator('main')).toHaveAttribute('data-chapter', stage);
  const field = page.locator('main input:not([readonly])').first();
  const input = (await field.count()) > 0;
  if (input) await field.fill('3.75');
  await button('Start Guided Tour').click();
  await expect(card).toHaveAttribute('data-chapter', stage);
  await button('End Guided Tour').click();
  await expect(card).toHaveCount(0);
  if (input) await expect(field).toHaveValue('3.75');
  await page
    .locator('[data-tour-id="draft"]')
    .evaluate((node) => node.removeAttribute('data-tour-id'));
  await button('Start Guided Tour').click();
  await expect(page.getByRole('alert')).toContainText(
    'Tour control unavailable',
  );
  await button('Dismiss Guide Error').click();
  await button('End Tour').click();
  await expect(button('Start Guided Tour')).toBeFocused();
});
