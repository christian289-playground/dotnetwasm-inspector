import { boot, ready, fail } from './lab.js';

const MAX_BYTES = 64 * 1024 * 1024;
const $ = id => document.getElementById(id);
const drop = $('drop');
const fileInput = $('file');
const typeSearch = $('type-search');
const showGenerated = $('show-generated');
const typeList = $('types');
const methodSearch = $('method-search');

let api = null;
let pendingFile = null;
let latestOpen = 0;
let selectedId = null;

// 파일 내용에서 온 문자열은 모두 textContent로만 넣습니다.
function element(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

const bracketed = names => names.map(name => `[${name}]`).join(' ');
const count = value => value.toLocaleString('ko-KR');

async function analyze(name, read, preferredType) {
  const ticket = ++latestOpen;
  $('error').hidden = true;
  $('progress').textContent = `${name} 분석 중…`;
  try {
    const bytes = await read();
    // 파싱은 메인 스레드를 잠시 막으므로 진행 문구가 먼저 그려지게 합니다.
    await new Promise(resolve => setTimeout(resolve, 30));
    if (ticket !== latestOpen) return;
    const report = JSON.parse(api.Load(bytes));
    if (report.error) throw new Error(report.error);
    showReport(report, bytes.length, preferredType);
  } catch (error) {
    if (ticket !== latestOpen) return;
    $('result').hidden = true;
    $('error').textContent = `${name}: ${error.message}`;
    $('error').hidden = false;
  } finally {
    if (ticket === latestOpen) $('progress').textContent = '';
  }
}

function openFile(file) {
  if (!file || document.body.dataset.state === 'error') return;
  if (!api) {
    pendingFile = file;
    $('progress').textContent = `준비가 끝나면 ${file.name} 파일을 분석합니다.`;
    return;
  }
  analyze(file.name, async () => {
    if (file.size > MAX_BYTES) throw new Error('파일이 64 MB를 넘어 분석하지 않습니다.');
    try {
      return new Uint8Array(await file.arrayBuffer());
    } catch {
      throw new Error('파일을 읽지 못했습니다. 폴더이거나 접근할 수 없는 파일일 수 있습니다.');
    }
  });
}

function openSample() {
  analyze('sample.dll', async () => {
    const response = await fetch('./sample.dll').catch(() => null);
    if (!response?.ok) throw new Error('샘플 파일을 불러오지 못했습니다.');
    return new Uint8Array(await response.arrayBuffer());
  }, 'Analyzer');
}

function showReport(report, size, preferredType) {
  $('asm-name').textContent = report.name;
  $('asm-counts').textContent = `형식 ${count(report.typeCount)}개 · 메서드 ${count(report.methodCount)}개 · 파일 ${count(Math.ceil(size / 1024))} KB`;
  $('asm-facts').replaceChildren(...report.facts.map(({ label, value }) => {
    const row = element('div');
    row.append(element('dt', '', label), element('dd', '', value));
    return row;
  }));

  const hidden = report.referenceCount - report.references.length;
  $('ref-title').textContent = `참조 어셈블리 ${count(report.referenceCount)}개${hidden ? ` (${count(report.references.length)}개만 표시)` : ''}`;
  $('ref-list').replaceChildren(...report.references.map(reference => {
    const item = element('li');
    item.append(element('strong', '', reference.name), element('span', 'muted', `${reference.version} · ${reference.token}`));
    return item;
  }));

  typeSearch.value = '';
  selectedId = null;
  $('result').hidden = false;
  $('explorer').hidden = report.typeCount === 0;
  $('empty-types').hidden = report.typeCount !== 0;
  if (report.typeCount === 0) {
    $('empty-types').textContent = report.forwardersOnly
      ? '이 파일은 다른 어셈블리로 형식을 전달합니다. 메서드를 보려면 해당 형식을 정의한 DLL을 열어 주세요.'
      : '이 파일에 직접 정의된 형식이 없습니다.';
    return;
  }
  renderTypes();
  const initial = (preferredType && [...typeList.querySelectorAll('button')].find(button => button.dataset.name === preferredType))
    ?? typeList.querySelector('button');
  if (initial) select(Number(initial.dataset.id));
}

function renderTypes() {
  const { groups, matched, shown } = JSON.parse(api.Search(typeSearch.value, showGenerated.checked));
  typeList.replaceChildren(...groups.map(group => {
    const section = element('section');
    section.append(element('h3', '', group.namespace || '(전역 네임스페이스)'));
    for (const type of group.types) {
      const button = element('button', 'type');
      button.type = 'button';
      button.dataset.id = type.id;
      button.dataset.name = type.name;
      if (type.id === selectedId) button.setAttribute('aria-current', 'true');
      button.append(element('span', 'type-name', type.name), element('span', 'kind', type.kind));
      section.append(button);
    }
    return section;
  }));
  typeList.scrollTop = 0;
  $('type-count').textContent = matched === 0
    ? (typeSearch.value.trim() ? '일치하는 형식이 없습니다.' : '컴파일러 생성 항목만 있습니다.')
    : shown < matched ? `${count(matched)}개 중 ${count(shown)}개 표시. 검색어로 좁혀 보세요.`
    : `형식 ${count(matched)}개`;
  if (!typeList.querySelector('[aria-current]')) {
    selectedId = null;
    showDetailMessage(matched ? '목록에서 형식을 선택해 주세요.'
      : typeSearch.value.trim() ? '다른 형식 이름이나 네임스페이스로 검색해 보세요.'
      : '컴파일러 생성 항목 표시를 켜 보세요.');
  }
}

function select(id) {
  selectedId = id;
  methodSearch.value = '';
  for (const button of typeList.querySelectorAll('button')) {
    if (Number(button.dataset.id) === id) button.setAttribute('aria-current', 'true');
    else button.removeAttribute('aria-current');
  }
  renderDetail();
  $('methods').scrollTop = 0;
}

// 사용자가 직접 고른 경우, 좁은 화면에서는 목록 아래의 상세 영역으로 이동합니다.
function choose(button) {
  select(Number(button.dataset.id));
  if (matchMedia('(max-width: 760px)').matches) $('detail').scrollIntoView({ block: 'start' });
}

function showDetailMessage(message) {
  $('detail-message').textContent = message;
  $('detail-message').hidden = false;
  $('detail-body').hidden = true;
}

function renderDetail() {
  if (selectedId === null) return;
  const type = JSON.parse(api.Describe(selectedId, methodSearch.value, showGenerated.checked));
  if (type.error) return showDetailMessage(type.error);

  $('type-namespace').textContent = type.namespace || '(전역 네임스페이스)';
  $('type-title').textContent = type.name;
  $('type-attributes').textContent = bracketed(type.attributes);
  $('type-declaration').textContent = type.declaration;
  $('type-summary').textContent = type.summary;
  $('methods').replaceChildren(...type.methods.map(method => {
    const item = element('li', 'method');
    item.dataset.name = method.name;
    if (method.attributes.length) item.append(element('p', 'attributes', bracketed(method.attributes)));
    item.append(element('code', 'signature', method.signature), element('p', 'method-details', method.details));
    return item;
  }));
  $('method-count').textContent = type.matched === 0 ? (methodSearch.value.trim() ? '일치하는 메서드가 없습니다.' : '표시할 메서드가 없습니다.')
    : type.methods.length < type.matched ? `${count(type.matched)}개 중 ${count(type.methods.length)}개 표시. 이름으로 좁혀 보세요.`
    : `메서드 ${count(type.matched)}개`;
  $('detail-message').hidden = true;
  $('detail-body').hidden = false;
}

$('pick').addEventListener('click', () => fileInput.click());
$('sample').addEventListener('click', openSample);
fileInput.addEventListener('change', () => {
  const [file] = fileInput.files;
  fileInput.value = ''; // 같은 파일을 다시 골라도 change가 발생하도록
  openFile(file);
});

// 창 어디에 놓아도 받습니다. 기본 동작을 막지 않으면 브라우저가 파일을 열어 버립니다.
const carriesFiles = event => event.dataTransfer?.types.includes('Files');
addEventListener('dragover', event => {
  if (!carriesFiles(event)) return;
  event.preventDefault();
  drop.classList.add('over');
});
addEventListener('dragleave', event => {
  if (!event.relatedTarget) drop.classList.remove('over');
});
addEventListener('drop', event => {
  if (!carriesFiles(event)) return;
  event.preventDefault();
  drop.classList.remove('over');
  openFile(event.dataTransfer.files[0]);
});

typeSearch.addEventListener('input', renderTypes);
showGenerated.addEventListener('change', () => {
  renderTypes();
  renderDetail();
});
methodSearch.addEventListener('input', renderDetail);

typeSearch.addEventListener('keydown', event => {
  const first = typeList.querySelector('button');
  if (!first || (event.key !== 'ArrowDown' && event.key !== 'Enter')) return;
  event.preventDefault();
  if (event.key === 'ArrowDown') first.focus();
  else choose(first);
});
typeList.addEventListener('keydown', event => {
  if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
  event.preventDefault();
  const buttons = [...typeList.querySelectorAll('button')];
  const step = event.key === 'ArrowDown' ? 1 : -1;
  const next = buttons[buttons.indexOf(document.activeElement) + step];
  if (next) next.focus();
  else if (step < 0) typeSearch.focus();
});
typeList.addEventListener('click', event => {
  const button = event.target.closest('button');
  if (button) choose(button);
});

try {
  const { exports, runtime } = await boot(import.meta.resolve('./_framework/dotnet.js'));
  api = exports.Analyzer;
  $('pick').disabled = false;
  $('sample').disabled = false;
  ready(`실행 준비 완료 · .NET ${runtime.runtimeBuildInfo.productVersion}`);
  if (pendingFile) openFile(pendingFile);
} catch (error) {
  $('progress').textContent = '';
  fail(error);
} finally {
  pendingFile = null;
}
