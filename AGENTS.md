# STool v2 开发指南

修改代码或界面前，先阅读 [ARCHITECTURE.md](ARCHITECTURE.md) 与 [DESIGN.md](DESIGN.md)，并核对相关实现。

## 不可违背的铁律

1. **视觉与交互以 [DESIGN.md](DESIGN.md) 为唯一真源**：
   - 主强调色锁定 Apple 蓝 `#0066CC`，所有按钮保持纯扁平，严格“纯文本”或“纯图标”，禁止图标+文字混排。
   - Windows 中英文混排严格使用 `Segoe UI, Microsoft YaHei UI`，只用 `400 / 700` 字重，禁止 `500 / 600` 与中文等宽回退。
   - 不得擅自发明未经约定的快捷键。
2. **UI/UX 设计原则**：

> Avoid unnecessary secondary labels and descriptions. Let the layout do the explaining.

3. **工程约束**：
   - 严禁把旧版 v1 的架构包袱（腾讯云、4 槽位账号复用、`HttpListener`、`ForegroundPaste`、低信噪比像素测试）带入 v2。
   - 仅保留 `README.md`、`ARCHITECTURE.md`、`DESIGN.md` 三份活文档，不堆积过程审计文档。
