# タスクJSON・notes・結果JSONの受け渡し

- 画面: Windows アプリ「タスクリスト」。ユーザーはここで回答・承認する。
- データ: repos.json の各リポジトリの `<path>\.tasks\<id>.json`（1タスク1ファイル、UTF-8）。
  差分は `<id>.patch`（実装レビュー用はセッションが vcs.md の手順で生成し、
  承認待ち受領時にアプリが作り直す）、作業メモはセッションが書く `<id>.notes.md`。
- **タスクJSONを書くのはアプリだけ。** セッションは読むだけ（状態・回答・差し戻しコメント・
  session_id・予約ファイルの確認）。状態遷移・ロック・履歴の管理もアプリ側で、セッションは関知しない。
- セッションが書いてよいのは notes.md と、レビュー用の機械差分（vcs.md）、デバッグ資料（debug.md）だけ。
- タスクを人に示すときは id とタイトルで書く（URL は無い）。

## notes.md（`.tasks\<id>.notes.md`）

セッションの作業メモであり、承認画面に出る「## 計画」「## デバッグ結果」の受け渡し。見出しは次の4つに固定し、
中身は工程が進むたびに書き換える（追記で膨らませない）。アプリはこの内容を画面に出し、
必要ならタスクJSONの plan 等へ写す。

```markdown
## 計画
目的 / 変更内容 / 変更予定ファイル / 確認方法 / 前提 / リスク / 難易度
（変更不要の調査ものは、ここに報告を書く）

## 調査メモ
関係箇所・再現結果など、実装とデバッグで要ることだけ。コードの丸写しはしない。

## デバッグ結果
自動で確認したこと（結果付き） / ユーザーに確認してほしいこと（手順と期待結果）

## レビュー指摘（未解決）
blocked で止まったときに、残った指摘を書く。解決したら空にする。
```

再開時はまず notes.md を読み、済んだ工程を繰り返さない。notes.md が無ければ新規として始める。

## 結果JSON

形は SKILL.md のとおり。アプリはこれを受けてタスクJSONを更新する
（summary・planned_files・changed_files・questions・状態）。セッションは結果JSON以外で
状態を伝えようとしない。summary は承認・回答画面の先頭に出るので、結論先・1〜3行で書く。

## repos.json

このスキルフォルダの `repos.json`。repo名 → path / vcs（tfs か git）/ branch / build /
never_checkin / checkin_comment / push / debug_dir / debug_db / debug_db_write。
タスクの repo 名が repos.json に無ければ `blocked`（summary にその旨）。
