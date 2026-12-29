import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { join } from 'node:path';
import { verify } from './browser.mjs';

async function dropDuringBoot(page) {
  // 실제 런타임 다운로드를 잠시 보류해 캐시나 기기 속도와 무관하게 부팅 중에 놓는다.
  const gate = Promise.withResolvers();
  const wasm = '**/_framework/*.wasm';
  await page.route(wasm, async route => {
    await gate.promise;
    await route.continue();
  });
  try {
    await page.reload({ waitUntil: 'commit' });
    await page.waitForSelector('#topbar nav');
    await page.evaluate(() => {
      for (const name of ['first.dll', 'last.dll']) {
        const dataTransfer = new DataTransfer();
        dataTransfer.items.add(new File(['not a PE'], name));
        window.dispatchEvent(new DragEvent('drop', { dataTransfer, cancelable: true }));
      }
    });
    assert.match(await page.textContent('#progress'), /last\.dll/);
  } finally {
    gate.resolve();
  }
  await page.waitForSelector('#error');
  assert.match(await page.textContent('#error'), /last\.dll/);
  assert.equal(await page.textContent('#progress'), '');
  await page.unroute(wasm);
}

await verify(async (page, checkPage) => {
  const status = await page.textContent('#status');
  assert.match(status, /\.NET 11\./);
  console.log(`✓ ${status}`);
  const input = page.locator('#file');
  await input.setInputFiles({ name: 'bad.dll', mimeType: 'application/octet-stream', buffer: Buffer.from('not a managed DLL') });
  await page.waitForSelector('#error');
  assert.match(await page.textContent('#error'), /bad\.dll/);
  assert.ok(await page.isHidden('#result'));
  await page.click('#sample');
  await page.waitForSelector('#result');
  assert.equal(await page.textContent('#asm-name'), 'Inspector');
  assert.match(await page.textContent('#asm-facts'), /\.NETCoreApp,Version=v11\.0/);
  assert.match(await page.locator('#ref-list li', { hasText: 'System.Runtime11.' }).first().textContent(), /^System\.Runtime11\.0\.0\.0/);
  await page.check('#show-generated');
  const total = await page.locator('#types button').count();
  assert.match(await page.textContent('#asm-counts'), new RegExp(`형식 ${total}개`));
  await page.fill('#type-search', 'NoSuchTypeInInspector');
  assert.match(await page.textContent('#type-count'), /일치하는 형식이 없/);
  assert.ok(await page.isHidden('#detail-body'));
  await page.fill('#type-search', 'Analyzer');
  await page.click('button[data-name="Analyzer"]');
  await page.fill('#method-search', 'Load');
  const load = page.locator('#methods li[data-name="Load"]');
  assert.match(await load.locator('code').textContent(), /string Load\(byte\[\] image\)/);
  assert.match(await load.textContent(), /JSExport/);
  assert.ok(await page.isHidden('#error'));
  await checkPage();
  console.log('✓ 잘못된 파일 거부 후 샘플 복구·형식 검색·메서드 서명');

  // .NET 11의 System.IO는 구현 없이 다른 어셈블리로 형식을 전달한다.
  const runtimes = execFileSync('dotnet', ['--list-runtimes'], { encoding: 'utf8' });
  const [, version, root] = runtimes.match(/^Microsoft\.NETCore\.App (11\.\S+) \[(.+)\]$/m);
  const requests = [];
  const record = request => requests.push(request.url());
  page.on('request', record);
  await input.setInputFiles(join(root, version, 'System.IO.dll'));
  await page.getByRole('heading', { name: 'System.IO', exact: true }).waitFor();
  assert.match(await page.textContent('#asm-counts'), /형식 0개/);
  assert.ok(await page.isHidden('#type-search'));
  assert.match(await page.innerText('#result'), /형식을 전달/);
  page.off('request', record);
  assert.deepEqual(requests, []);
  await page.click('#sample');
  await page.waitForSelector('#type-search');
  assert.equal(await page.textContent('#type-title'), 'Analyzer');
  console.log('✓ 로컬 형식 전달 DLL 분석·빈 목록 안내·샘플 복구');

  await dropDuringBoot(page);
  await checkPage();
  console.log('✓ 부팅 중 마지막으로 놓은 파일 분석');
});
