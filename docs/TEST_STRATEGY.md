# テスト戦略

このドキュメントは、`ghpmv` のテストをどの層で担保し、どの変更でどの検証を行うかをまとめたものです。GEI と組み合わせた手動のエンドツーエンド検証手順は [MANUAL_TEST_PLAN.md](MANUAL_TEST_PLAN.md) にまとめています。

## 基本方針

`ghpmv` の移行処理の多くは決定的な .NET ロジックですが、重要な機能は実際の GitHub GraphQL API と GitHub Projects の Web UI に依存します。そのため、速いローカルテストだけで完結させず、次の層を組み合わせて品質を担保します。

- ネットワーク不要のロジックは単体テストで高速に検証する。
- GraphQL のスキーマ、権限、ページネーション、mutation の前提は実 API 統合テストで確認する。
- GitHub UI の変更に弱いブラウザー自動化は専用 E2E として分離する。
- 配布物は publish 後に `--version` が起動することを smoke test で確認する。
- リリース前や手順検証前は、GEI + `ghpmv` の手動 E2E で実運用に近い流れを確認する。

## テスト層

| 層 | 場所 | 目的 | 外部依存 | 実行タイミング |
|---|---|---|---|---|
| 単体・ロジックテスト | `tests/Ghpmv.Core.Tests`、`tests/Ghpmv.Browser.Tests` の非 E2E テスト | CSV 解析、snapshot model、mapping、verify 差分、import conflict、UI snapshot serialization を検証する。 | なし | ローカルの .NET 変更と、.NET に影響する PR。 |
| 実 API 統合テスト | `tests/Ghpmv.Integration.Tests` | GraphQL 接続、export/import/verify、View の API 設定、organization Issue Field lifecycle、collaborator/repository/Team link、user-owned project、item resume/relink を実 GitHub API で検証する。 | `GHPMV_TEST_TOKEN` と fixture 用 org/project 変数。Team link E2E のため、token owner は source/target 両 organization で disposable Team を作成・削除でき、classic PAT は `admin:org`、fine-grained PAT は **Members: Read and write** が必要。ローカルと資格情報のない PR では skip。 | secrets が使えるリポジトリ CI の .NET 変更 PR、毎日の scheduled run、手動実行、API 変更時のローカル検証。 |
| ブラウザー E2E テスト | `tests/Ghpmv.Browser.Tests` の単一共有 E2E シナリオ | 一つの source export / target Project / import / BrowserSession で collaborator、View、Workflow の round-trip と drift 検出を検証する。`BrowserE2eArchitectureTests` が独立 E2E entry point の追加を禁止する。 | `GHPMV_BROWSER_STATE`、`GHPMV_TEST_TOKEN`、source/target fixture org。未設定時は skip。 | `src/Ghpmv.Core/Browser` 変更時とリリース前に手動実行。scheduled/nightly は未実装。 |
| 手動移行テスト | [MANUAL_TEST_PLAN.md](MANUAL_TEST_PLAN.md) | GEI repository migration、`ghpmv export`、mapping CSV 補完、`ghpmv import`、`ghpmv verify`、UI 目視確認までの実運用フローを検証する。 | source/target org、PAT、browser profile、必要に応じて EMU/GHEC-DR 環境。 | リリース候補前、移行手順の検証前。 |
| CI packaging smoke test | `.github/workflows/ci.yml` | Release build、self-contained publish、framework-dependent publish、`--version` 起動を確認する。 | GitHub Actions runner、`global.json` で指定した .NET SDK。 | .NET に影響する PR の build/test 成功後。 |

`IssueFieldLifecycleIntegrationTests` は共有 fixture の既存 field を再利用せず、毎回一意な organization Issue Field を作成します。これにより `createIssueField` の初回作成経路を必ず通し、Project への link、read-back、update、delete まで確認します。

`GitHubGraphQLClientTests` は pagination の各ページに `nodes` 配列が必要であることを検証します。空配列は正常な0件として扱い、後続ページがあれば継続します。一方、`nodes` の欠落・null・配列以外、および connection が object でない場合は `GitHubGraphQLException` とし、途中ページでも不完全な結果を正常終了として返しません。GraphQL schema が null を許容する場合も、この全件列挙メソッドでは取得完了を確認できないため、空配列とは区別します。

`ProjectExporterTests` と `ProjectVerifierTests` は、Export と Verify の再取得で [GraphQL の pagination](https://docs.github.com/en/graphql/guides/using-pagination-in-the-graphql-api) を検証します。初回の `first` は Linked repositories が 100、Views・Workflows・`configuration.visibleFields`・Item の `fieldValues` が 50、Draft Issue の `assignees` が 20、View の `groupByFields`・`verticalGroupByFields`・`sortByFields` が 10 です。[公開 schema](https://docs.github.com/public/fpt/schema.docs.graphql) の各 connection で `hasNextPage` が true の場合だけ、親の ID とその connection の `endCursor` から続きを取得し、API の順序で追加します。`pageInfo` の欠落、不正な継続 cursor、ページ間の同一 ID などはエラーとし、不完全な snapshot を比較に使いません。

[Project の Fields は最大 50 件](https://docs.github.com/en/issues/planning-and-tracking-with-projects/learning-about-projects/about-projects)です。テストでは少数のノードでも継続ページを返す模擬応答を使い、製品上限を超えるデータを作成せずに cursor の扱いを検証します。Linked repositories は 101 件のケースも検証します。

120件の pagination 統合テストの project / draft 作成は `MutationAsync` の create policy を使います。応答不明の作成を query 用の再試行で重複実行し、期待件数と異なる project を作ることを防ぎます。これは一覧欠落を解消する処理ではありません。

## ローカル実行

まず、認証情報がなくても実行できる deterministic suite を回します。実 API 統合テストと browser E2E は、それぞれ必要な環境を用意したうえで別に実行します。

```powershell
dotnet restore Ghpmv.slnx
dotnet build Ghpmv.slnx -c Release --warnaserror
dotnet test tests/Ghpmv.Core.Tests/Ghpmv.Core.Tests.csproj -c Release --no-build
dotnet test tests/Ghpmv.Browser.Tests/Ghpmv.Browser.Tests.csproj -c Release --no-build --filter "Category!=E2E"
```

変更箇所が明確な場合は、対象プロジェクトだけを回して内側のループを短くします。

```powershell
dotnet test tests/Ghpmv.Core.Tests/Ghpmv.Core.Tests.csproj -c Release
dotnet test tests/Ghpmv.Integration.Tests/Ghpmv.Integration.Tests.csproj -c Release
dotnet test tests/Ghpmv.Browser.Tests/Ghpmv.Browser.Tests.csproj -c Release --filter "Category!=E2E"
```

CLI 起動、version 表示、packaging、Playwright の配布形態に関わる変更では publish smoke test も行います。

```powershell
dotnet publish src/Ghpmv.Cli -c Release --self-contained true -r win-x64 -o artifacts/sc-win-x64
artifacts/sc-win-x64/ghpmv.exe --version

dotnet publish src/Ghpmv.Cli -c Release --self-contained false -o artifacts/fdd
dotnet artifacts/fdd/ghpmv.dll --version
```

## 大規模 Item import の性能回帰テスト

`LargeMigrationPerformanceTests` は通常の Core deterministic suite に含まれ、実 GitHub への通信は行いません。1,000 / 5,000 / 10,000 Items の snapshot と、その末尾3件以外が完了済みの実 SQLite resume state を用意します。`ItemImporter.ImportAsync`、`GitHubGraphQLClient`、`ResumeStateStore` は製品実装を実行し、HTTP handler だけを cursor pagination と作成結果を保持する疑似 API に置き換えます。Issue / Pull request の混在と Draft Issue をそれぞれ検証し、新規作成、位置復元、archive、完了後の再実行、全 target ID と再開状態の永続化を確認します。

| 測定値 | 末尾3件の処理予算 |
|---|---|
| target 一覧の API requests | Draft Issue は最大 `ceil(N / 100)`、返却 nodes は最大 `N`。Issue / Pull request は content ごとの membership lookup だけで最大 `3`、返却 nodes は最大 `3`。 |
| API requests 全体 | 一覧 requests に加え、最大 `3 × 4`。 |
| SQLite checkpoints | 最大 `3 × 5`。fixture 作成時の保存は除外。 |
| SQLite logical payload bytes | N にかかわらず最大 `3 × 5 × 1,024` bytes。trigger で `resume_logs` の Item header と `item_entries`、`draft_baselines` のキー・payload を累計。後者2テーブルの DELETE も旧行のサイズを加算。 |
| 完了後の再実行 | 追加 API requests と SQLite writes がともに0。 |

これらは増加を検出する上限であり、現在の全件走査や全ログ保存を必要な動作として要求するものではありません。走査・checkpoint・payload が減る最適化は通過します。API request / nodes の超過は handler 内でも打ち切り、退行時に CI の処理量が膨張することを防ぎます。成功時にもテスト出力へ requests、pages、nodes、checkpoints、logical payload bytes を記録します。

```powershell
dotnet test --project tests\Ghpmv.Core.Tests\Ghpmv.Core.Tests.csproj -c Release -- --filter-method "*LargeMigrationPerformanceTests*" --output Detailed
```

新規 Import では 100 / 200 / 400 Issues の累積書き込みを `4,096 × N` bytes 以下、membership lookup を最大 `N`、target 一覧 nodes を0、API requests 全体を最大 `4 × N` に制限します。token が読めない Project membership が `null` として返った場合は、その lookup だけ target 全体を走査します。Draft Issue 101件と既存 Draft B 件（0 / 100）では一覧取得と baseline 保存が各1回、API requests が `2 × N + 2` 以下、累積書き込みが `4,096 × N + 32 × B` bytes 以下であることを確認します。

上限はこの fixture のデータ長を前提とします。field values、assignee 解決、失敗・pending recovery、browser、ネットワーク遅延、rate limit、実行時間、allocation / CPU、SQLite journal / page の物理書込量は測定対象外です。pending recovery は `ItemImporterResumeTests` と `ItemImporterTargetLookupTests`、旧 DB 移行と rollback は `ResumeStateStoreTests` が検証します。SQLite schema / 保存形式を変更するときは test 用 trigger による計測も更新してください。

## 環境変数が必要なテスト

実 API / browser E2E は、開発環境や fork PR で壊れないように、必要な secret や browser state が未設定なら skip します。

ここで扱う `GHPMV_TEST_*` はメンテナー向けの共有 fixture テスト用です。通常の利用者が Project を移行する際の token 権限ではありません。移行用の最小権限は README の [Token permissions](../README.md#token-permissions)、fixture を新規作成する権限は [MANUAL_TEST_PLAN.md の 4.3](MANUAL_TEST_PLAN.md#fixture-token-permissions) を参照してください。

Organization、Project番号、repository、browser profile、GEI、user mappingなどの非secret値は、コメント付きの [`tests/e2e.settings.jsonc`](../tests/e2e.settings.jsonc) にまとめています。環境固有の値は、このファイルを `tests/e2e.settings.local.jsonc` にコピーして編集してください。local fileはgitignoreされます。別の場所に置く場合は、`GHPMV_E2E_SETTINGS`にそのfile pathを設定します。

Organization、Project番号、repositoryなどのfixture値は、既存の`GHPMV_TEST_*`環境変数、`tests/e2e.settings.local.jsonc`、共有`tests/e2e.settings.jsonc`の順で解決します。Browser E2EのPATとstorage-state pathは、JSONCでsideごとに指定した環境変数を優先します。sourceとtargetが同じGitHub deploymentの場合だけ、未設定値を互換用の`GHPMV_TEST_TOKEN`と`GHPMV_BROWSER_STATE`へfallbackします。deploymentをまたぐ場合はside別の環境変数が必須で、同じ変数名も指定できません。PAT、browser cookie、storage-stateの内容はJSONCへ保存せず、JSONCにはそれらを保持する環境変数名だけを記載します。

実API integration suiteは既存どおり単一の`GHPMV_TEST_TOKEN`を使用し、sourceとtargetが同じGitHub deploymentにある構成を対象にします。JSONCのsource/target API originが異なる場合は誤ったhostへ書き込まず、明示的に失敗します。GitHub.comからGHEC with data residencyなどdeploymentをまたぐ検証は、source/target別tokenとbrowser stateを使うbrowser/manual E2Eで行います。

| 変数 | 使用箇所 | 意味 |
|---|---|---|
| `GHPMV_TEST_TOKEN` | 統合テスト、browser E2E | fixture org に対して SSO authorization 済みの token。integration suite では source/target 両 organization の disposable Team を作成・削除できる token owner 権限に加え、classic PAT の `admin:org` または fine-grained PAT の **Members: Read and write** が必要。単一tokenで両orgを操作するため、cross-organization構成では通常classic PATを使う。 |
| `GHPMV_TEST_ORG` | 統合テスト、browser E2E | source fixture organization。未設定時はテスト側の既定値を使う。 |
| `GHPMV_TEST_TARGET_ORG` | 統合テスト、browser E2E | target fixture organization。未設定時はテスト側の既定値を使う。 |
| `GHPMV_TEST_PROJECT_NUMBER` | 統合テスト | source fixture project number。未設定時は共有 fixture 番号を使う。 |
| `GHPMV_TEST_FIXTURE_REPO` | 統合テスト | source fixture repository の short name。 |
| `GHPMV_TEST_TARGET_FIXTURE_REPO` | 統合テスト | relink テストで使う target fixture repository の short name。 |
| `GHPMV_BROWSER_STATE` | browser E2E | `ghpmv login` で作成した Playwright storage-state file の path。 |

browser state は手で編集せず、CLI で作成または更新します。

```powershell
dotnet run --project src/Ghpmv.Cli -- setup --browsers
dotnet run --project src/Ghpmv.Cli -- login --profile source
```

browser E2E が失敗した場合は、最初に次のどれかを切り分けます。

- 製品側のロジック不具合
- 認証や session の失効
- fixture の内容変更
- GitHub UI selector の変更

selector や UI 前提が変わった場合は、実装修正と合わせて [BROWSER_AUTOMATION_PLAN.md](BROWSER_AUTOMATION_PLAN.md) または `docs/ui-maps/` を更新します。

## CI 方針

PR workflow の `.github/workflows/ci.yml` は最初に PR 全体の変更 path を分類し、該当する検証だけを実行します。

1. `changes` が変更を workflow、extension、.NET 影響範囲に分類する。削除と rename の移動元も判定対象にする。
2. workflow、gh-aw 生成物（`.github/aw/` と `.gitattributes`）、gh-aw compiler の `tools/gh-aw/go.mod`、または ghalint 設定の変更時は、`ghalint` で GitHub Actions workflow の品質を確認する。gh-aw が生成する `*.lock.yml` は compiler 管理の job と OTLP 環境変数が無効化できない ghalint policy に該当するため lint 対象から除き、代わりに `tools/gh-aw/go.mod` の正確なバージョンで再コンパイルして、コミット済みの生成物と一致することを検証する。Dependabot は `gomod` として gh-aw CLI の依存バージョンを更新する。更新 PR では `gh aw compile` を実行して生成ファイルも更新する。その後、`actions.lock` を検証する。
3. extension 変更時は、`Extensions` で `.mjs` module の構文を確認する。
4. .NET に影響する変更時は、`build-test` で restore、warnings as errors の build、Ubuntu / Windows の deterministic tests を行う。
5. .NET に影響する変更時は、reusable workflow の `.github/workflows/live-api.yml` で実 GitHub API 統合テストを実行する。
6. .NET に影響する変更時は、`publish` で self-contained / framework-dependent の成果物を作成し、実行可能な成果物に対して `--version` smoke test を行う。
7. `CI gate` が、分類上必要な job がすべて成功したことを確認する。

branch ruleset が要求する既存 check 名は維持します。非該当の `ghalint`、`build-test`、`publish` は軽量な no-op として成功し、不要な SDK setup、restore、test、publish は実行しません。`Live GitHub API` は必須 check ではないため、.NET 非該当時は job 自体を skip します。

通常の `Test deterministic suites` step では、`tests/Ghpmv.Core.Tests` と `tests/Ghpmv.Browser.Tests` の非 E2E テストだけを実行します。実 API 統合テストは専用の `Live GitHub API` check に分離し、repository secrets / variables がある PR で実行します。fork PR など資格情報を利用できない PR では安全に実行を省略し、`pull_request_target` は使用しません。

Live API integration suite はテストを直列実行し、`--stop-on-fail on` で最初の失敗後に残りのテストを開始しません。失敗したテストの `finally` による disposable resource の後片付けと TRX 出力は完了させ、失敗結果の artifact upload と原因の報告も維持します。プロセスの強制終了や workflow 全体のキャンセルではありません。失敗が確定した後も残りのテストの API 操作や polling timeout を待ち続けることを避けます。

Integration job は通常15分前後で完了しますが、item の反映待ち（最大5分）や rate limit の待機で延びることがあるため、job の `timeout-minutes` を30分にしています。`dotnet test` には `--timeout 25m` を指定し、job がキャンセルされる前にテストを打ち切ります。打ち切られた場合は終了コード3で失敗し、途中までの TRX に実行中だったテストが失敗として記録されるため、通常の失敗と同じく artifact upload と原因の報告を行います。ただし、実行中だったテストの後片付けは完了しない場合があります。`--output Detailed` で各テストの完了と所要時間をログへ逐次出力し、TRX は成否にかかわらず artifact として7日間保存します。各 run の Step Summary には、TRX から集計したテスト数、所要時間の合計、所要時間の長い上位10件を出力します。

Item を作成した直後の読取テストは、mutation の返却 ID または `resume-state.db` からロードした target ID がすべて `items` connection に現れることを `ProjectItemReadiness` で確認してから export / verify します。GraphQL の直接 ID lookup では120件が存在するのに一覧の `totalCount`・nodes が72件しかなく、REST 一覧や preview 無効化でも同じ欠落があることを実 API で確認しています。一覧件数だけでは準備完了を判定できません。各 polling は先頭から全ページを読み直し、一回の観測で全 ID が揃うことを要求します。archived item も対象に含め、異なる観測の部分結果を合成しません。5秒間隔・最大5分で打ち切り、未反映件数と経過時間を記録します。この準備待ちはテストの assertion や製品の export / import 動作を変更しません。

Item の準備待ちでは project ID と各 polling の件数に加え、直近最大5件の HTTP 応答メタデータ（UTC 開始時刻、所要時間、API host、HTTP status、server date、rate-limit remaining/reset、Retry-After）を記録します。待機開始前の直近の作成応答も含み、各出力後にバッファを消去します。タイムアウト時だけ、共有の最大15秒の追加予算で read-only probe を行います。Project の存在・number・closed・viewerCanUpdate、archive 状態を指定した一覧と既定の一覧それぞれの totalCount・先頭最大5件の ID・pageInfo、および未反映 ID 最大5件の直接 lookup（null、型、archive 状態、所属 project ID）を記録します。直接 lookup だけが成功すれば一覧側の反映不整合、異なる project ID や archive 指定による差があれば対象・filter の問題を調べられます。ただし、一回の観測で GitHub 内部の根本原因までは断定できません。probe の失敗やキャンセルでも元の timeout を保持し、成功への読み替えや追加の書き込みは行いません。token、認証 header、リクエスト本文、タイトルや本文、raw response、GitHub request ID は出力せず、既存の Actions ログと TRX artifact から確認できます。

120件の pagination テストが readiness timeout になった場合は、さらに最大15秒の read-only 比較を一回だけ実行します。同じ GraphQL operation で `node` root の先頭・末尾100件、`organization.projectV2` root の先頭100件、および作成で返された全120 IDの直接 lookup を比較します。返却件数・totalCount・pageInfo の継続フラグ・作成順の番号、全 ID が同じ project の非 archive draft として確認できた件数を記録します。100件の window は完全な pagination の代わりではなく、成功判定にも使いません。タイトル・本文・raw response は記録せず、probe の成功・失敗にかかわらず元の timeout を再送出し、`finally` で disposable project を削除します。

`ResumeStateStoreTests` は旧 JSON の一括移行、破損 DB の fail-closed、busy timeout、rollback と hot journal 復旧、キャンセル、操作全体の排他、旧 JSON / `.bak` のロックからの独立性を検証します。レポートは同じ確定済み DB revision から JSON / HTML を別々に出力し、出力失敗が DB commit や元の例外を取り消さないこと、JSON がなくても CLI で DB から HTML を生成できることを確認します。

Status Update の drift 作成が実 API で失敗した場合は、HTTP status、request ID、failure reason、再送回数、サニタイズ済み GraphQL error の種別・要約・path を標準エラーへ記録します。追加の read-only 取得は最大15秒で打ち切り、import-log の確定済み target ID に対する件数・新規 ID 数だけを記録します。本文、token、raw API response は出力しません。readback が失敗しても元の mutation 例外を保持し、作成の自動再送やテスト成功への読み替えは行いません。取得時点で増分がないことは eventual consistency 下で副作用がなかった証明にはなりません。

`.github/workflows/live-api.yml` は毎日 18:17 UTC（03:17 JST）にも default branch から実行され、`workflow_dispatch` で手動実行できます。scheduled/manual run では token 未設定と test skip を失敗扱いにします。共有 fixture への mutation が競合しないよう、PR を含むすべての live API run は同じ concurrency group で直列化します。`cancel-in-progress: false` と `queue: max` により実行中の run を維持し、後続 run は待機開始順に最大100件まで保持します。新しい待機 run が既存の待機 run を置き換えることはありませんが、待機枠が満杯の場合は追加の run がキャンセルされます。キューはこのリポジトリの同じ concurrency group にのみ適用され、ローカルの手動実行は排他しません。

## 変更内容別の検証目安

まず変更を否定できる最小のテストを回し、境界をまたぐ変更では検証範囲を広げます。

| 変更領域 | 最小検証 | 広げる条件 |
|---|---|---|
| Snapshot record、mapping CSV、verify diff logic | `tests/Ghpmv.Core.Tests` | snapshot schema や verify output が import/export contract に影響する場合。 |
| GraphQL query、pagination、rate-limit、import/export/View mutation | 関連する `tests/Ghpmv.Integration.Tests` | query/mutation contract や GitHub 権限が関わる場合。 |
| Item import の resume/relink/archive/order | `ItemImporterLogicTests` と `tests/Ghpmv.Integration.Tests/ItemImporterTests.cs` | repository / user mapping の意味が変わる場合。 |
| Browser selector、View/Workflow の UI-only settings、browser profile | `GHPMV_BROWSER_STATE` を設定した `tests/Ghpmv.Browser.Tests` | GitHub UI の挙動や UI discovery note が変わる場合。View の name/layout/filter/visible fields は実 API 統合テストでも検証する。 |
| CLI command routing、options、packaging、update check | 対象の CLI/core test と publish smoke test | release artifact や install 手順に影響する場合。 |
| ドキュメントのみ | Markdown review。コマンドを変えた場合は可能な範囲で実行確認。 | テスト setup、credential、release gate、手動移行期待値を変える場合。 |

## Fixture 運用

共有 fixture org / project はテスト対象の一部として扱います。再現性を保つため、次のルールを守ります。

- 手動 UI 編集よりも、[MANUAL_TEST_PLAN.md](MANUAL_TEST_PLAN.md) の CLI fixture setup command を優先する。
- source / target の fixture repository 名を、テストで使う環境変数と一致させる。
- 手動検証やローカル E2E の失敗で作成された target project は片付ける。
- fixture の形を意図的に変える場合は、テスト、ドキュメント、UI discovery note を同じ変更で更新する。

## リリース前チェック

リリース候補を切る前に、少なくとも次を実行または確認します。

- clean checkout で deterministic suite が成功する。
- `GHPMV_TEST_TOKEN` を設定した実 API 統合テストが成功する。
- 新しい `GHPMV_BROWSER_STATE` を使った browser E2E が成功する。
- 実行可能な supported RID について self-contained publish smoke test が成功する。
- framework-dependent publish smoke test が成功する。
- 移行挙動を変える release では、[MANUAL_TEST_PLAN.md](MANUAL_TEST_PLAN.md) の GEI + `ghpmv` 手順を通す。