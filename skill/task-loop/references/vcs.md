# TFS と git の手順

repos.json の `vcs` で分ける。コマンドは PowerShell。`tf` と `msbuild4` は `~\.local\bin` の薄いラッパー
（`tf.cmd` → VS2022 の TF.exe、`msbuild4.cmd` → .NET 4.0 の MSBuild.exe）。許可設定をこの短い名前で書けるようにするため。

共通: タスクごとの作業場所は作らず、共有ワークスペース（repos.json の `path`）でファイル単位に分ける。
アプリのファイル予約により、同じファイルを2つのタスクが同時に触ることはない。
編集してよいのは予約取得済みのファイルだけ。チェックインは必ずそのタスクのファイルを列挙して行う。
`never_checkin`（例: `*/My Project/licenses.licx`）と `.tasks\` 配下はチェックインに含めない。

## 差分（実装レビュー用）

差分ファイルは `.tasks\<id>.patch` の1つで、生成する主体とタイミングが2つある。

- **承認画面用**: セッションが `waiting_approval` を返した受領時に、アプリがバージョン管理から
  実差分を取得して作り直し（上書きし）、承認画面に出す。これが承認の根拠になる正本。
- **実装レビュー用**: レビューは承認待ちより前なので、その時点ではアプリ生成分はまだ無い・古い。
  作業セッションが、レビューの前に次のコマンドで同じ `.tasks\<id>.patch` へ機械的に生成する。
  修正後の再レビューでも、生成し直してから見せる。

どちらも手書きや要約した patch は作らない。生成コマンドは必ずファイルへリダイレクトし
（UTF-8）、差分全文をツール出力として受け取らない。作業セッションの文脈に差分全文を入れず、
レビュアーには `.tasks\<id>.patch` のパスを渡して読ませる（中身を貼らない）。

対象ファイルは `changed_files` から `never_checkin` と `.tasks\` 配下を除いたもの。
空白区切りで列挙し、各パスを引用符で囲む。対象が空なら生成せず、レビューに進まない。

```powershell
# TFS（path をカレントにして）
Set-Location "<path>"
tf vc diff <"対象ファイル" を空白区切り> /format:unified | Out-File -FilePath "<path>\.tasks\<id>.patch" -Encoding utf8
# git（差分は UTF-8 で出るので、先にコンソールの出力エンコーディングを合わせる）
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
git -C "<path>" diff HEAD -- <"対象ファイル" を空白区切り> | Out-File -FilePath "<path>\.tasks\<id>.patch" -Encoding utf8
```

生成したら、差分の中身は読まずに、ファイルが空でないことだけ確かめる
（`(Get-Item "<path>\.tasks\<id>.patch").Length` が 0 より大きい）。
空・コマンド失敗のときは、古い patch のままレビューせず、対象ファイルの列挙と
新規ファイルの追加状態（下記）を確認して生成し直す。それでも作れなければ `blocked`
（summary に理由）。

新規ファイルは、TFS なら `tf vc add` 済みなら diff に出る。git なら対象ファイルだけ
`git -C "<path>" add -N -- <"対象ファイル" を空白区切り>` してから diff する。

## TFS（サーバー ワークスペース）

- `tf` は `/collection` を付けず、マップ済みフォルダ（`path`）をカレントにして実行する。
- サーバー ワークスペースなのでファイルは読み取り専用。編集前に予約ファイルだけ `tf vc checkout`。
  新規ファイルは `tf vc add`。

### チェックイン（デバッグ承認で再開したときだけ）

```powershell
Set-Location "<path>"
tf vc get <ファイル> /preview /noprompt          # サーバーに新しい版があるか
```

1. 新しい版がなければ 3 へ。
2. あれば `tf vc get <ファイル> /noprompt`。衝突が出たら `tf vc undo` はせず、
   衝突ファイルを記録して `blocked` で返す。自動マージできたら repos.json の `build` で
   ビルドし直し、失敗したら `blocked`（summary に理由）。
3. `tf vc checkin <ファイル> /comment:"<画面名：変更内容>" /noprompt`
   - ファイルは changed_files のうち、実際に保留中の変更があるもの
     （`tf vc status <ファイル> /format:brief` で確かめる）。never_checkin は除く。
   - コメントは repos.json の `checkin_comment` の形（ジット生産管理なら「画面名：変更内容」）。
4. 出力からチェンジセット番号を拾い（「チェンジセット 1234」「Changeset #1234」）、
   `done` の summary に `C1234` の形で書く。

## git

git のリポジトリを repos.json に足す前に、git が入っているか確かめる。ブランチは repos.json の `branch`。

### チェックイン（デバッグ承認で再開したときだけ）

1. `git -C "<path>" status` で、自分の changed_files 以外の変更に触れないことを確かめる。
   他人の変更が同じファイルにある場合は `blocked`。
2. 最新を取り込む必要があれば `git -C "<path>" pull --rebase`。衝突したら
   `git rebase --abort` して `blocked`（summary に衝突ファイル）。
   取り込んだら repos.json の `build` でビルドし直し、失敗したら `blocked`。
3. `git -C "<path>" add -- <changed_files（never_checkin を除く）>` のあと
   `git -C "<path>" commit -m "<title>" -- <同じファイル>`。
   ファイルを列挙することで、他のタスクやユーザーの変更を巻き込まない。
4. repos.json の `push` が true のときだけ `git -C "<path>" push`。既定は push しない。
5. コミットIDを `done` の summary に書く。
