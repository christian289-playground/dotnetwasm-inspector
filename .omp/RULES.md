# GitHub CLI 계정

이 저장소에서는 GitHub CLI를 항상 `christian289` 계정으로 사용한다.

- `gh` 명령이나 원격 git 작업(`push`, `fetch`, `pull`) 전에 활성 계정을 확인하고, 다르면 전환한다.

  ```sh
  gh api user --jq .login          # christian289 여야 한다
  gh auth switch -u christian289
  ```

- `GH_TOKEN`/`GITHUB_TOKEN` 환경 변수가 있으면 전환한 계정보다 우선하므로, 설정되어 있으면 해제한다.
- 원격 저장소: `christian289-playground/dotnetwasm-inspector`
- 커밋은 `feat: 모래 도구 추가`처럼 관례형 접두사와 한글 설명으로 나눈다. 푸시는 요청된 배포 범위에서만, 로컬 검증을 마친 뒤 한 번으로 모은다. 강제 푸시하지 않는다.

# .NET WebAssembly 실험실

- Blazor 없이 `Microsoft.NET.Sdk.WebAssembly`를 쓴다. 계산은 C#, 입출력은 JS로 분리한다. 캔버스는 프레임당 한 번 RGBA 버퍼를 넘긴다. 픽셀마다 JS를 호출하지 않는다.
- GitHub Pages는 정적 호스팅이다. COOP/COEP 헤더나 공유 메모리에 의존하지 않는다. .NET은 단일 스레드로 실행한다. 별도 Worker는 메시지만 주고받는다.
- `dotnetwasm-toy`는 목록만 제공한다. `dotnetwasm-{sand,ray,chip8,inspector,playground}`는 각각 독립 저장소와 Pages 사이트다. 사이트 간 이동은 공개 주소로, 사이트 내부 모듈·워커·리소스는 상대 경로로 참조한다. 사용자 파일과 코드는 브라우저에서만 처리한다.
- 각 저장소에서 `npm ci`, `npm run build`, `npm test`로 해당 저장소의 하위 경로를 확인한다. GitHub Actions에서 검증된 정적 파일만 Pages에 직접 배포한다. 앱은 `publish/wwwroot`를 기준으로 `_framework`를 빠뜨리지 않는다. Jekyll을 거치지 않는다. 브랜치 게시로 바꿀 때는 게시 루트에 `.nojekyll`이 필요하다.

# DLL 분석기 (`dotnetwasm-inspector`)

## 사용 기술과 역할

- `src/Inspector.csproj`와 `Directory.Build.props`는 .NET 11 WebAssembly로 C# 분석기를 빌드한다. `src/wwwroot/lab.js`는 `dotnet.js`로 런타임을 시작하고, `main.js`는 파일 입력·검색·결과 표시를 담당한다.
- `src/Analyzer.cs`는 `[JSExport]`로 `Load`, `Search`, `Describe`를 노출한다. `System.Text.Json` 소스 생성기로 결과와 오류를 JSON으로 직렬화한다.
- `src/AssemblyModel.cs`는 `PEReader`와 `MetadataReader`로 PE 구조와 .NET 메타데이터를 읽는다. `src/MetadataNames.cs`는 `ISignatureTypeProvider`를 구현해 제네릭·배열·참조 형식을 C# 표기로 바꾼다.

## 구현 방식

- 파일을 선택하거나 끌어 놓으면 브라우저에서 바이트 배열로 읽어 `Load`에 넘긴다. 부팅 중에는 마지막으로 놓은 파일만 보관한다. 입력 파일은 서버로 보내거나 실행하지 않으며 파일에서 읽은 문자열은 `textContent`로 표시한다.
- `<Module>`을 제외한 형식 정의를 색인하고 네임스페이스와 형식 이름으로 검색한다. 컴파일러 생성 항목은 기본으로 숨긴다. 형식을 선택하면 해당 메서드의 서명·특성·메타데이터 토큰과 IL 본문 크기 등을 읽는다.
- 게시 시 분석기 자체의 Webcil 변환 전 어셈블리를 `sample.dll`로 복사한다. `scripts/build.mjs`가 게시된 `wwwroot`를 `artifacts/site`로 옮긴다. `.github/workflows/pages.yml`은 Playwright로 Chrome에서 `/dotnetwasm-inspector/` 하위 경로를 검증한 뒤 같은 산출물을 배포한다.

## 기술적 한계

- .NET 메타데이터가 있는 PE 파일만 분석한다. 한 번에 한 파일, 최대 64 MiB다. 네이티브 실행 파일은 분석할 수 없으며, 형식 전달 전용 DLL은 참조를 자동으로 따라가지 않으므로 실제 정의가 있는 DLL을 따로 열어야 한다.
- 원본 소스를 복원하거나 IL 명령을 역어셈블하지 않는다. 서명 데이터가 1,024바이트를 넘으면 해석을 생략하고, 긴 선언과 서명은 2,000자에서 잘라 표시한다.
- 형식은 처음 50,000개를 색인하고 검색 결과는 최대 500개를 표시한다. 메서드는 선택한 형식에서 처음 20,000개를 검색하고 최대 300개를 표시한다. 참조 어셈블리는 최대 500개를 표시한다. 검색 범위 밖의 항목은 검색어를 좁혀도 나오지 않는다.
- 파일 전체를 메모리에 읽고 브라우저 주 스레드에서 동기적으로 분석하므로 큰 파일이나 복잡한 메타데이터는 화면 응답을 일시적으로 지연시킬 수 있다.
