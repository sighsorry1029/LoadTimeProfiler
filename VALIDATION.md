# LoadTimeProfiler 검증 기록

## 2026-12-07 — LogFilteringEnabled

- Debug 빌드는 경고와 오류 없이 완료됐습니다. 출력 및 Steam 클라이언트 설치본 SHA-256은 `73BE2C0BACC79088E25D84816D174ACE32520AE9AC51DD4AC092F38BDE7CA63A`입니다.
- 관리형 로그 43건, 회귀 17건, 리로드 22건이 통과했습니다. 껐다가 다시 켜도 기존 규칙을 유지하고 변경은 다음 시작부터 적용됩니다.
- 격리 클라이언트에서 기본 활성화 216건, 비활성화 100건이 통과했습니다. ConfigManager 등록 항목과 저장 동작을 검사했습니다. 격리 전용 서버 비활성화 검사 80건도 통과했습니다. 비활성화 시 필터 및 로거 추적 패치가 없고 목록 자동 등록이 생략됩니다.
- ShutUp 이름을 사용하는 모의 어셈블리로 충돌 검사 111건이 통과했습니다. 실제 ShutUp 및 QuietLogs와의 동시 실행, 서버 월드 진입, 원격 접속, Release 빌드는 확인하지 않았습니다.

## 2026-12-07 — 모드별 로그 설정 자동 등록

- 일반판 Debug 빌드는 경고와 오류 없이 완료됐습니다. 출력과 Steam 클라이언트 patchers 설치본의 SHA-256은 모두 `C42284D8B55125288751B33B456FF93EFF98FA3C79395276EB741FF892D937D6`입니다.
- 관리형 로그 검사 42건, 회귀 검사 17건, 자동 리로드 검사 22건이 통과했습니다. GUID 정렬, 이름 변경, 중복 키 적용 순서, 기존 주석과 미로드 항목 보존, 반복 등록 시 파일 내용 및 수정 시각 유지를 확인했습니다.
- 격리한 실제 전용 서버 런타임에서 ConfigManager 없이 초기화 검사 163건이 통과했습니다. 시작 계측을 꺼도 새 항목이 등록됐습니다. ConfigManager를 포함한 격리 클라이언트 검사 215건도 통과했습니다. 설정 연동은 등록된 항목을 통해 검사했습니다.
- 실제 운영 서버 설치, 서버 월드 시작, 원격 접속, 화면에서의 체크박스 조작, Release 빌드는 수행하지 않았습니다.

## 2026-12-07 — 일반판 로그 간소화

- `main`에서 헤더 재작성과 개별 플러그인 Start 패치를 제거했습니다. 시도별 결과를 순서대로 추가합니다. 모드 순위는 반올림 전 누적 100ms 이상인 상위 10개까지 표시합니다. 단계별 표의 기준은 그대로입니다. 아래 항목은 각 변경 당시의 기록입니다.
- Debug 빌드 경고와 오류는 0건입니다. 출력 DLL과 Steam patchers 설치본의 SHA-256은 모두 `F80FDEC7FF7BAE95CF235ABD75402BEF5151B05F81157B118B778F14A262E7E5`입니다.
- 회귀 17건, 로그 39건, 설정 리로드 22건, 격리 Unity 클라이언트 172건, 전용 서버 초기화 161건이 통과했습니다. PowerShell 5.1과 7에서 헤더 없는 로그와 이전 형식, 실패·재접속 및 잘린 로그를 검사했습니다.
- Valheim 1.0.32에서 프로필 사본으로 로컬 호스트 월드에 진입하고 정상 종료했습니다. 시작 40.96초, 접속 25.74초를 기록했습니다. 로그 한 개에서 단계 12행과 모드 순위 14행을 읽었습니다. 이전 일반판 예시는 65줄, 이번 예시는 40줄입니다. 각 1회 실행으로 속도 차이를 판정하지 않았습니다.
- Release 빌드, 전용 서버 월드 진입, 원격 멀티플레이는 수행하지 않았습니다.

## 2026-12-07 — 계측 범위를 브랜치별로 고정

이전 기록의 Debug 전용 상세 출력은 분리 전 동작입니다. 현재 `main`은 항상 요약을, 로컬 `codex/detailed-profiling`(`2ba52d8`)은 항상 상세 보고서를 생성합니다. 계측 스위치를 끄면 보고서를 생성하지 않습니다. 상세 브랜치의 선택적 `WorkTiming` 연동을 사용하는 모드는 일반판에 해당 타입이 없는 경우를 처리해야 합니다.

- 양쪽 모두 Debug 및 DEBUG 심볼을 뺀 별도 Debug 빌드가 경고와 오류 없이 완료됐습니다. Release 빌드와 패키징은 수행하지 않았습니다.
- Steam patchers에 설치한 최종 일반판 Debug의 SHA-256은 빌드 출력과 같은 `EB36B9D01EFE9A12476626BA4E8F5B0BB714F1D3312FFFA63D00510BC24ADF28`입니다. 상세판 Debug는 `AC3478C7776781742BA5D59EF1BD9D4238882D3EF6939FAECE4AC6462C9B7749`입니다.
- 두 심볼 구성에서 일반판 회귀 검사 17건, 상세판 18건이 각각 통과했습니다. 로그 검사 일반 39건과 상세 40건, 자동 리로드 각 22건이 통과했습니다. 상세판의 로그·리로드·격리 클라이언트 검사는 끝의 빈 줄 정리 전에 실행했고 최종 DLL로 회귀 검사와 실제 게임 실행을 다시 확인했습니다.
- Valheim 1.0.32에서 기존 참고표가 있는 프로필 사본으로 각 최종 DLL을 한 번씩 실행해 로컬 호스트 월드에 진입하고 종료했습니다. 일반판은 시작 42.34초, 월드 진입 25.85초로 65줄을 기록했습니다. 상세판은 42.18초와 26.45초로 추가 관찰을 포함해 328줄을 기록했습니다. 각 실행에서 로그 하나가 생성됐습니다. 단일 실행으로 성능 차이를 판단할 수 없습니다.
- PowerShell 5.1과 7에서 분석기 검사를 통과했습니다. 실제 로그 두 개에서 완료된 구간 4개, 단계 24행, 순위 48행, 상세 작업 48행을 CSV로 추출했습니다.
- 격리 Unity 클라이언트에서 일반판 활성화 및 ConfigManager 연동 213건, 비활성화 147건, 상세판 활성화 159건이 통과했습니다. 일반판 전용 서버 초기화 검사 161건이 통과했습니다. 전용 서버 월드 진입과 원격 멀티플레이는 확인하지 않았습니다.

## 2026-12-07 — 초 단위 요약과 개발용 상세 보고서 형식 2

일반용 출력은 Debug 구성에 `-p:DefineConstants=TRACE -p:DeployToGame=false -p:OutputPath=bin/CompactCheck/ -p:IntermediateOutputPath=obj/CompactCheck/`를 지정해 별도로 검증했습니다. Release의 DefineConstants도 TRACE입니다. 실제 Release 빌드나 패키징은 수행하지 않았습니다.

- 두 빌드 모두 경고·오류 0건입니다. 일반 검사본 SHA-256은 `A619F30B161949B418B9F5594D26C8CE5F6AA939369C0B6B7AC3B082424A781D`, Steam에 설치한 Debug는 `81BFFE4F2CAF748754E5BB270BAC0133EEF8C8938E8A0CC187DC7F64879A832D`입니다. 설치본과 출력 파일의 해시가 일치했습니다.
- Valheim 1.0.32에서 기존 참고표가 있는 프로필 사본으로 각각 한 번 로컬 호스트에 접속했습니다. 일반용은 65줄로 시작 40.31초, 접속 25.14초를 기록했습니다. Debug는 327줄로 시작 41.350360초, 접속 24.911540초, 추가 관찰 10.005906초를 기록했습니다. 두 실행 모두 로그 하나만 남겼습니다. 성능 우열을 판정할 반복 측정은 하지 않았습니다.
- 관리형 회귀 검사 일반 17건, Debug 18건과 각 빌드의 로그 40건, 자동 리로드 22건이 통과했습니다. 헤더 재접속 갱신, 지연 보고 순서, 순위 제한 및 시간 표시를 포함합니다.
- Windows PowerShell 5.1과 PowerShell 7에서 분석기 검사를 통과했습니다. 실제 형식 1과 2 파일을 함께 읽고 두 새 로그의 단계 합계, 순위 정렬, CSV 변환을 확인했습니다.
- 격리 Unity 클라이언트에서 일반용 활성화 및 ConfigManager 연동 213건, Debug 활성화 159건, 일반용 비활성화 147건이 통과했습니다. 일반용 전용 서버 초기화 검사 161건이 통과했습니다. 전용 서버 월드 진입과 원격 멀티플레이는 미검증입니다.

## 2026-12-07 — 단일 텍스트 보고서 형식 1

- Debug 빌드 경고·오류 0건. Steam 패처 설치본과 출력 DLL의 SHA-256은 `5A0A9742F5E5592AF7482AC280AF22FFAB370B0B21D0D2500DD5A4B116F17212`로 일치했습니다.
- 관리형 회귀 16건, 로그·설정 40건, 자동 리로드 22건을 통과했습니다. 새 로그 보관 검사는 오래된 텍스트 로그를 정리해도 기존 JSONL이 남는지 확인합니다.
- [분석 스크립트](tools/Read-LoadProfiles.ps1)의 [검사](tests/RunReportReaderTests.ps1)가 Windows PowerShell 5.1과 PowerShell 7.6에서 통과했습니다. 여러 파일, 순서가 바뀐 세션, 불완전한 행, 이스케이프, 숫자 해석과 CSV 변환을 확인했습니다.
- Valheim 1.0.32에서 기존 참고표를 유지한 프로필 사본으로 로컬 호스트에 접속했습니다. 통합 로그 1개(16,500바이트)만 생성됐습니다. 시작 39,659.916ms, 접속 24,556.586ms, 이후 관찰 10,008.468ms를 기록했습니다. 버전 29개, 작업 48행 등 실제 로그의 11개 섹션을 읽고 CSV 변환을 확인했습니다.
- 격리 Unity 클라이언트 검사에서 계측 활성화 213건과 비활성화 147건, 전용 서버 초기화 검사 161건이 통과했습니다. 원격 접속과 전용 서버 월드 로딩은 검사하지 않았습니다. 아래 JSONL 및 모드별 비교는 이전 빌드의 기록입니다.

## 2026-12-07 — 단일 계측 스위치로 통합한 Debug

`ProfilingEnabled`를 켜면 아래 비교의 Detailed 범위를 측정합니다. 아래 30회 비교는 모드를 통합하기 전 빌드의 기록입니다.

- Debug 빌드 경고·오류 0건. Steam 패처 설치본과 출력 DLL의 SHA-256은 `B5C12E3E318E59BCE267ADDB98C30478DDCF77512445094E6836FF5264AF199C`로 일치했습니다.
- 관리형 회귀 15건, 로그·설정 40건, 자동 리로드 22건이 통과했습니다. 상세 콜백 조회에 필요한 BepInEx 설정 경로를 격리 검사에 추가하고 재실행했습니다.
- Steam 초기화 실패 후 정상 세션에서 재실행했습니다. Unity 클라이언트에서 계측 활성화 및 ConfigManager 연동 213건, 비활성화 147건을 통과했습니다. 비활성화 시 두 형식의 보고서가 모두 생성되지 않았습니다.
- Valheim 1.0.32 로컬 호스트에서 기존 참고표가 있는 프로필 사본으로 한 번 접속했습니다. 참고표 계측 18개와 상세 콜백 89개를 설치했습니다. 텍스트와 JSONL 182행, 완료 세션 2개, 스폰 이후 10.008초 관찰, CSV 변환을 확인했습니다.
- 전용 서버 런타임의 격리 초기화 검사 161건이 통과했습니다. 전용 서버 월드 로딩, 원격 접속과 화면 조작은 검증하지 않았습니다.

## 2026-12-07 — 계측 모드 분리 후 Debug

최종 DLL과 Steam 설치 폴더의 패처 SHA-256은 `408F4622C1686513D69FE8A51CA580931DDB85FD026E9F15C2602236AAC0F34A`입니다. Debug 빌드 경고·오류 0건, 관리형 검사 77건(회귀 15, 로그 40, 자동 리로드 22)이 통과했습니다.

Valheim 1.0.32 Windows 클라이언트에서 같은 프로필·월드·캐릭터의 사본으로 로컬 호스트를 실행했습니다. 독립 검사 플러그인을 포함해 29개 플러그인을 사용했습니다. 비교 대상은 미설치, 기존 커밋 `1c4b26a`의 Debug 빌드, 신규 Debug의 세 모드입니다. 번역 캐시, 자동 설정 쓰기 병합, 설정 자동 리로드와 시간 제한 보호를 껐습니다. 신규 계측에서는 JSON과 10초 추가 관찰을 켰습니다.

각 실행에서 독립 시계로 프로세스 시작부터 로비 Start 반환까지와 월드 전환부터 로컬 플레이어 및 지형 확인까지를 더했습니다. 아래는 조건마다 새 프로세스로 3회씩 실행한 합계의 중앙값(초)입니다. 로비에서 머문 시간은 제외했습니다.

| 참고표 | 미설치 | 기존 | Off | Basic | Detailed |
| --- | ---: | ---: | ---: | ---: | ---: |
| 기존 파일 유지 | 66.469 | 67.170 | 67.134 | 67.117 | 67.053 |
| 재생성 | 78.308 | 76.370 | 77.796 | 77.044 | 77.577 |

재생성 조건에서는 참고표와 DropNSpawn 프로필 캐시를 뺐습니다. 공유 디스크 캐시와 OS 파일 캐시는 유지했습니다. 기존 파일이 있어도 개별 작업은 다시 수행될 수 있습니다. 기존판과 Basic의 관측 범위가 두 조건 모두 겹쳤습니다. Basic은 기존판에서 중앙값 127~140ms가 걸린 상세 콜백 89개 설치를 생략했지만 전체 시간이 일관되게 줄어들지는 않았습니다.

비교와 별도로 직접 월드 진입과 선택적 작업 기록 API를 확인했습니다. [측정 안내](MEASUREMENTS.md)의 변환기로 실게임 JSONL 13개에서 완료된 세션 26개를 읽었습니다. 원격 접속과 전용 서버의 월드 로딩 성능은 측정하지 않았습니다.

격리한 Unity 클라이언트에서 ConfigManager와 자동 리로드를 함께 검사해 212건이 통과했습니다. 처음에는 검사 코드가 이전 설정 수 5개를 고정해 두 항목이 실패했습니다. 검증 대상 설정 목록의 길이를 사용하도록 검사를 고친 뒤 같은 DLL로 재실행했습니다. 전용 서버 런타임에서는 로그인·월드 시작 전에 차단하는 초기화 검사 161건이 통과했습니다. 화면 조작과 멀티플레이 동기화는 확인하지 않았습니다.

## 2026-12-03 — 1.3.3 Release

- Release DLL `1.3.3.0` 빌드가 경고·오류 없이 완료됐습니다. SHA-256은 `57B9D062AE00E7B1A9A8B90C7C7C11C5E3BCA986921FD4C6D96FCE70B6204A48`입니다.
- 이 DLL로 관리형 테스트 73건이 통과했습니다. 회귀 12건, 로깅 39건, 설정 자동 리로드 22건입니다. 실제 클라이언트·데디케이트 서버 실행과 성능 측정은 이번 릴리스에서 수행하지 않았습니다.

## 2026-09-10 — Valheim 1.0.7 대응 작업 트리

아래 2026-09-08 릴리스와 구분되는 1.3.2 변경입니다.

- 제품 및 관리형 회귀 harness의 게임 참조를 원본 `assembly_valheim.dll`로 전환했습니다. MSBuild `ResolveReferences`에서도 설치된 1.0.7 원본 경로가 선택됨을 확인했습니다. private Unity 메시지는 기존 AccessTools 조회를 유지하며 접근 불가능한 nameof 표현만 명시적 이름으로 바꿨습니다.
- BepInEx manifest 의존성은 `denikson-BepInExPack_Valheim-5.4.2350`입니다. Start To Lobby 시간 경계는 유지하며 문서/보고서에 Start 반환 뒤 인트로와 메뉴 조작 대기를 제외한다고 명시했습니다.
- `dotnet build LoadTimeProfiler.csproj -c Debug -p:DeployToGame=true`: 경고 0개, 오류 0개. 최종 DLL, 로컬 게임 `BepInEx/patchers/LoadTimeProfiler.dll`, 아래 두 native 검사에 사용한 사본의 SHA-256이 모두 `400232463B59D41ABAA64A7DD9ACEAF496CA9A7E1288D7A02D7449A47E53484E`로 일치합니다.
- 관리형 자동 검사: 기존 회귀 12/12, 로깅 39/39, config auto reload 22/22 통과. 성능 벤치마크는 생략했습니다.
- 최종 Release DLL 사전 빌드: `dotnet build LoadTimeProfiler.csproj -c Release -p:SkipReleasePackage=true` 성공, 경고 0개·오류 0개. 버전 `1.3.2.0`, SHA-256 `E0EF80C3F1C4B715654FD65F28D4FE391E8463E4F123D6D923E342B2EE6CC131`. 이 DLL을 대상으로 관리형 회귀 12/12, 로깅 39/39, config auto reload 22/22도 다시 통과했습니다.
- 원본 1.0.7 클라이언트 b25185596, Unity 6000.0.75f1, BepInEx 5.4.23.5의 격리 headless 실행: **171/171 통과**, 종료 코드 0. startup 기능 및 config auto reload on, ConfigManager 없음. 정상 Start To Lobby 완료와 새 Scope 설명을 확인했습니다.
- 신규 native 회귀는 별도 TextAsset/번역 사전에서 1.0 CSV의 escaped quotes·쉼표·언어별 재생·영어 fallback·누락 언어를 검사합니다. 실제 ZRpc 패치의 0/10/120/180초 설정과 일반/long 분기도 검사하고 설정/필드 값을 원복합니다. 실제 네트워크를 끊거나 타임아웃을 기다리는 검사는 아닙니다.
- 원본 1.0.7 데디케이트 b25185644 격리 실행: **161/161 통과**, 종료 코드 0. startup 기능 off, config auto reload on. 기존 fixture가 플랫폼 로그인·월드·네트워크 초기화를 차단하므로 서버 계측 완료/운영 서버 접속 검증으로 해석하지 않습니다.
- native probe의 TextAsset 검사 추가 중 .NET Framework facade와 Unity의 netstandard 2.1/ReadOnlySpan 참조 불일치가 드러나, probe 컴파일도 게임의 원본 mscorlib/System/System.Core/netstandard를 사용하도록 맞췄습니다. 제품 DLL의 타깃 프레임워크는 변경하지 않았습니다. 테스트 기본값은 Debug, native core 기본 경로는 현재 게임 설치 경로입니다.
- 첫 client 실행은 Steam이 꺼져 있어 SteamAPI 초기화와 로비 완료 관련 검사가 실패했습니다. CSV/timeout 검사는 통과했지만 그 실행 전체는 실패로 기록합니다. Steam을 백그라운드로 시작한 뒤 같은 제품 DLL로 재실행한 결과가 위 171/171입니다.

실행 증거(사용자 임시 폴더):

- `LoadTimeProfiler-tests-154d648d62ac4a76952458038f66fb14`
- `LoadTimeProfiler-logging-tests-e4a1e0338b9f4af39cc6fa5ecb86f508`
- `LoadTimeProfiler-autoreload-tests-43b559c5976345a7880c4e3798b4ae65`
- Release `LoadTimeProfiler-tests-fcc2509c08454c6a92d6151bab36e1aa`
- Release `LoadTimeProfiler-logging-tests-04bef09555b34ce5baa59ce71a4b0e24`
- Release `LoadTimeProfiler-autoreload-tests-6631eb84e2f44c10bf04c4d485053904`
- 성공한 client: `LoadTimeProfiler-unity-7d65fe60812842e2bce559b23673cc9f`
- 성공한 dedicated: `LoadTimeProfiler-unity-5924f4d7a50640c9881532fc092316fa`
- Steam 미실행으로 실패한 client: `LoadTimeProfiler-unity-fd46b952d5454f74bb4bb8e42cabb79b`

ConfigManager 실제 UI, 외부 Jotunn/ServerSync/AzuAntiCheat의 queue timeout, 원본 ShutUp/ConfigWatcher 조합, 호스트/원격 접속/크로스플레이, 저장/아이템 무결성, Linux, 성능 A/B는 이번에 확인하지 않았습니다. headless 그래픽/영상 오류가 있으므로 화면 표시·인트로 완료를 검증했다고 보고하지 않습니다. 기존 cfg·공개 API·패치 순서·서버 권한·아이템 로직은 변경하지 않았습니다.

## 2026-09-08 릴리스 이력

검증일: 2026-09-08. 배포 버전을 1.3.1로 올리고 아래 최종 DLL을 다시 검증했습니다. 뒤의 1.3.0 기록은 배포 전 기능 검증 이력이며, 이번 버전에서 반복한 검사와 구분합니다.

## 1.3.1 최종 산출물 검증

- Debug 빌드: `dotnet build LoadTimeProfiler.csproj -c Debug -p:DeployToGame=true` 성공, 경고 0개·오류 0개. 최종 DLL을 로컬 Valheim `BepInEx/patchers`에 자동 복사했고 SHA-256 일치를 확인했습니다: `F90851260295D5B4C5FC42D363E373D191AE52195E302D8E3848768B07F59268`.
- Release DLL 빌드: `dotnet build LoadTimeProfiler.csproj -c Release -p:SkipReleasePackage=true` 성공, 경고 0개·오류 0개. SHA-256: `F4A3F62D4F10F0BFE810B3954534445BE0582972601B10FF9B31D43B706E3517`. 패키징 전 검증에는 이 DLL을 직접 지정했습니다.
- Debug 자동 테스트: 회귀 12/12, 로깅 39/39, 자동 리로드 22/22 통과.
- Release 자동 테스트: 회귀 12/12, 로깅 39/39, 자동 리로드 22/22 통과. 성능 벤치마크는 반복하지 않았습니다.
- Release 실제 Unity 실행: 격리 headless 클라이언트에서 ConfigManager 포함, startup 기능 및 자동 리로드 활성 상태로 201/201 통과, 프로세스 종료 코드 0. 실행에 복사한 DLL과 최종 Release DLL의 해시가 일치합니다.
- 실행 도구의 기존 Gale `worldtest` 기본 경로가 없어 첫 호출은 게임 실행 전에 실패했습니다. 설치된 게임의 `BepInEx/core`를 `-BepInExCorePath`로 명시한 재실행이 위 성공 결과입니다.
- ConfigManager DLL은 아래 이력과 같은 파일을 사용했으며, 이번 릴리스 작업에서 수정하거나 재빌드하지 않았습니다.
- 실제 데디케이트 런타임은 이번 버전에서 반복하지 않았습니다. 아래 161개 결과는 1.3.0 DLL의 이전 검사입니다. 실제 화면 조작, 운영 월드·멀티플레이·동기화 및 성능 A/B도 미검증입니다.

최종 Release 검사 증거(사용자 임시 폴더):

- `LoadTimeProfiler-tests-34d2640803f94b428d546576a8bb785d`
- `LoadTimeProfiler-logging-tests-02ef69a4d96144d791f15b6266abdee1`
- `LoadTimeProfiler-autoreload-tests-7989984146e14247bf13e07e591d59a7`
- `LoadTimeProfiler-unity-7fbb50650b584bcda0ccb0b58f08ad34`

---

# 배포 전 1.3.0 기능 검증 이력

검증일: 2026-09-08. LTP cfg에 알 수 없는 섹션이나 잘못된 값이 있어도 정상 항목의 읽기·리로드·ConfigManager 편집을 허용하도록 변경했습니다. 파일 전체를 거부하던 기존 정책을 항목별 처리로 바꾸는 동작 수정입니다.

## 빌드와 산출물

- Windows, .NET SDK 10.0.200, .NET Framework 4.8, AnyCPU Release 빌드 성공.
- LTP 버전 1.3.0과 단일 patcher DLL, `BepInEx/config/sighsorry.LoadTimeProfiler.cfg`를 유지합니다.
- 최종 LTP DLL SHA-256: `D677DC76312FB9FBAB4EE3D5C25B96E1C9BD3458D125E496D2BA00800C26458F`.
- 검증에 사용한 ConfigManager 1.0.0 DLL SHA-256: `6295204E95436950E333950C97AAD35F9DAE990F48BC7B2A4A42A0886C1EFD6D`. 이번에는 ConfigManager를 수정하거나 재빌드하지 않았습니다.
- 기존 게임·서버 설치나 Gale 프로필의 DLL/cfg는 변경하지 않았습니다. 실행 검사는 임시 실행 파일·BepInEx·cfg·로그·savedir 및 읽기용 에셋 연결을 사용합니다.
- Release 패키지는 DLL, README, VALIDATION, CHANGELOG, manifest, icon을 포함하며 외부 라이브러리를 포함하지 않습니다.

## 이번 설정 정책

알 수 없는 섹션·키는 적용하지 않고 파일에 보존합니다. General의 누락되거나 잘못된 값은 해당 항목의 현재 값을 유지하며, 처음 읽는 파일에서는 기본값을 사용합니다. 존재하지만 잘못된 모드 규칙은 그 GUID의 현재 그룹 또는 처음 읽을 때의 Errors + Warnings를 사용합니다. GUID 규칙을 삭제하면 해당 모드는 Errors + Warnings 기본값으로 돌아갑니다.

중복 키는 마지막 유효 값을 읽으며 UI에서는 마지막 해당 키의 값을 고칩니다. 잘못된 섹션 헤더는 이전 섹션을 끝내므로 그 뒤의 텍스트를 엉뚱한 섹션에 적용하거나 수정하지 않습니다. UI는 누락된 현재 키/섹션을 필요한 경우에만 추가하며 구형 이름을 변환하거나 별칭으로 사용하지 않습니다.

UI 저장은 최신 디스크 내용을 읽고 선택한 값을 수정한 뒤, 유효한 다른 디스크 값까지 하나의 스냅샷으로 게시합니다. 관련 없는 잘못된 값·알 수 없는 텍스트·주석·BOM은 보존합니다. 직접 입력한 값의 타입/범위 오류, 파일 잠금·읽기 실패·잘못된 UTF-8·256KiB 초과·저장 중 외부 변경·종료 이후 접근은 여전히 오류이며 저장되지 않은 값을 게시하지 않습니다.

General 다섯 항목의 실제 동작은 시작 시 고정됩니다. UI와 cfg에서 변경한 General 값은 다음 실행에 적용하고, 활성 LTP 로그 필터의 그룹은 즉시 적용합니다. `ConfigAutoReloadEnabled` 기본 false, ShutUp/QuietLogs 충돌 정책, 선택적 ConfigManager 연동은 유지합니다.

## 자동 테스트

제품을 다시 빌드하는 대신 위 최종 DLL 경로를 명시하여 독립된 Windows .NET Framework x64 프로세스에서 실행했습니다.

| 검사 | 결과 | 범위 |
|---|---:|---|
| `RunRegressionTests.ps1` | 12/12 통과 | config 쓰기 최적화, lifecycle·중첩 계측, LocalizeKey 재생·무효화 |
| `RunLogFilteringTests.ps1` | 39/39 통과 | 항목별 설정 해석·저장·리로드·로그 필터·동시성 |
| `RunConfigAutoReloadTests.ps1` | 22/22 통과 | 실제 ConfigFile·파일 이벤트와 제어 가능한 메인 스레드 전달 큐 |

로깅 suite는 전체 파일 거부를 정답으로 삼던 검사를 항목별 처리 검사로 교체했습니다. 유효/무효 항목 혼합, 누락된 General, 구형 형태 cfg의 UI 편집, 잘못된 선택 값의 복구, BOM·공백·주석·구형/무효 행의 바이트 보존, 중복 키와 재시작 후 읽기, 잘못된 헤더 경계, 같은 진단 반복 방지를 포함합니다. 초기 읽기 실패로 모든 로그를 허용한 뒤 첫 정상 읽기에서 개별 무효 규칙이 기본 그룹으로 돌아가는 경우도 검사했습니다.

기존 16개 로그 그룹 조합, None/미지 비트, 같은 이름의 다른 GUID, 자체·미귀속 로거 통과, 명시적 저장/파일 교체/삭제와 복구, 동시 저장·리로드·스냅샷, 저장 실패의 파일·메모리 보존, 다른 Harmony owner 및 종료 정리도 유지했습니다.

ConfigManager 자체 harness는 이번에 반복하지 않았습니다. 동일 Manager DLL은 앞선 변경에서 외부 설정 13개, 파일 편집 12개, attribute 1개 및 HiddenSettingsParser 검사를 통과했습니다. 이번 LTP 연동은 아래 실제 Unity 실행에서 다시 검사했습니다.

## 실제 Unity/Mono 실행

Valheim 0.221.12, Unity 6000.0.61f1, BepInEx 5.4.23.3, Doorstop 4.4.0 환경입니다.

| 실행 | ConfigManager | 결과 | 종료 코드 |
|---|---|---:|---:|
| 격리 headless 클라이언트, startup 기능 on, ConfigAutoReload on | 포함 | 201/201 통과 | 0 |
| 실제 데디케이트 런타임, startup 기능 off, ConfigAutoReload on | 없음 | 161/161 통과 | 0 |

두 실행 모두 복사된 제품 DLL과 최종 DLL의 해시가 일치하며 실행 프로세스 종료를 확인했습니다. 클라이언트에서는 실제 ConfigManager 등록/조회/저장 콜백으로 미인식 섹션과 잘못된 다른 값이 있어도 로그 체크박스를 저장하고, General이 없는 구형 형태의 문서에 현재 키를 추가하는 경로를 확인했습니다. 유효한 디스크의 다른 항목을 즉시 병합하고, 무효 항목과 주석을 유지하는지 실제 파일과 로그 출력으로 검사했습니다. Start To Lobby 보고서와 General 시작 값 고정도 확인했습니다.

두 런타임에서 LTP 자체 타이머가 잘못된 A 규칙만 유지하면서 유효한 B 규칙을 반영하는지 확인했습니다. 다른 모드 cfg의 실제 파일 저장 이벤트→BepInEx ThreadingHelper→ConfigFile.Reload 경로, 메인 스레드 콜백, SaveOnConfigSet 원복, 연속 저장·같은 파일의 여러 객체·삭제/재생성·서비스 종료도 검사합니다.

데디케이트 검사는 실제 `valheim_server.exe`와 서버 어셈블리를 사용하지만, 테스트 전용 Harmony 가드가 FejdStartup.Awake와 ZNet.Awake의 플랫폼 로그인·월드·네트워크 초기화를 막습니다. 접속자나 ConfigManager 없이 서버 런타임의 파일 리로드를 검증하는 검사이며, 운영 서버 월드나 실제 접속·ServerSync 전송을 검증한 것은 아닙니다. 클라이언트도 서버에 접속하거나 월드를 만들지 않았습니다.

그래픽 없는 실행이므로 ConfigManager의 실제 화면 클릭·회색 표시·입력 포커스·UI 배율은 미검증입니다. 그래픽/플랫폼 오류가 기록될 수 있으며 게임 전체의 무오류 동작을 보장하지 않습니다. 원본 ShutUp/QuietLogs 실행은 이번 범위에 포함하지 않았습니다. 직전 LTP 빌드 `D1ECF48270B191964B9815386435CF0072604EFCE029D911F9AD9408C8AFB44D`에서는 ShutUp 이름의 무동작 테스트 어셈블리로 충돌/읽기 전용 경로 96개를 검사했으며, 이를 이번 최종 DLL 재검증으로 간주하지 않습니다.

실행 증거는 임시 폴더에 보관합니다:

- `LoadTimeProfiler-tests-efa7f9925bef42bd851fd51bcc680729`
- `LoadTimeProfiler-logging-tests-ae099735ee4f4e248965aa3ef15bd34f`
- `LoadTimeProfiler-autoreload-tests-0ae2a1b5bb534b0a969b69e18b6dcd2a`
- `LoadTimeProfiler-unity-116675db4a7f46468946a1508fef441c`
- `LoadTimeProfiler-unity-50580652e9264c0d9e82d0e426f7d980`

## 비용과 한계

변경은 파일이 바뀌었거나 UI에서 저장할 때의 해석·편집 경로에 한정됩니다. 매 프레임 검색이나 UI 재생성, 매 로그 호출 스택 분석을 추가하지 않았습니다. 기존 LTP 500ms 타이머와 불변 스냅샷 조회는 유지합니다. 파일 재읽기·해석·해시·외부 모드 콜백 비용은 남으며 CPU·GC·로딩 시간·FPS/tick A/B는 측정하지 않았습니다.

유효한 항목별 결과를 한 번 게시해도 외부 편집기가 저장을 잠시 멈춘 상태를 완성된 편집과 완전히 구분할 수는 없습니다. 최종 디스크 확인 뒤 다른 프로세스가 rename/replace하는 경쟁도 완전한 CAS로 막지 못합니다. 이러한 한계는 파일 이벤트 병합과 원자적 교체만으로 해결되지 않습니다.

다른 모드의 범용 cfg 리로드는 설정값 갱신을 실행할 뿐, 초기 캐시·이미 설치한 패치·생성된 객체를 재구성하지 않습니다. 외부 모드의 자체 watcher/명시적 Save/무거운 콜백과 ServerSync/Jotunn 동기화 정책은 그 모드에 남습니다. 이번 변경은 네트워크 소유권·권한·중복 처리·아이템 생성/삭제 로직을 수정하지 않습니다.

## 아직 필요한 검증

1. 화면에서 실제 체크박스·숫자·Edit·Reset을 조작하고 서로 다른 UI 배율/모드 조합 확인.
2. 운영 월드의 데디케이트 서버에서 수정·저장한 뒤 접속/재접속과 ServerSync/Jotunn 동기화 등록·미등록 항목 확인.
3. 원본 ShutUp/QuietLogs 및 자체 watcher·캐시·명시적 Save를 사용하는 실제 모드팩 조합.
4. Linux 파일시스템, 장시간 실행, 대량 cfg/저장 부하, frame/tick/GC 비용.
5. 외부 설정 변경 콜백의 실제 월드·아이템 동작과 소실/복제 방지 확인.
