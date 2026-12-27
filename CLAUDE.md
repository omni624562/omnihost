# OmniHost 專案規則

- 改到程式（`*.cs`、`*.xaml`、`Assets/`、`Lang/`、`*.csproj`、`tests/`）時，commit 前要用 `/regression` 跑完整回歸測試並全部通過。只改文件不用跑。
- 測試沒有全部通過就不 commit；先回報失敗的項目與原因。
