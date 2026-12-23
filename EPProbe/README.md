# EPProbe

供Agent使用的安装在EP专用服务器或客户端上的 BarotraumaEP 探针MOD.

你可以根据自己的测试需求灵活组织调整目录结构以及文档脚本组织方式, 结合Agent与脚本通过它的HTTP接口现场执行C#代码,以便高效验证代码想法, 查看并行情况, 复现问题, 跑回归测试等等.

## 编译和安装

需要 .NET 8 SDK 和 EP 的编译输出.

```
dotnet build CSharp/Standalone/EPProbe.sln -c Release -p:EPGameDir=<EP 目录>
```

服务端和客户端分开放时用 `-p:EPServerDir=` `-p:EPClientDir=` (也可以用同名环境变量). 
把输出的 `bin/EPProbe/` 复制成 EP 的 `LocalMods/EPProbe/` 并启用, 然后 `tools/probe.ps1 server /ping`. 
服务器与客户端的具体操作见 [docs/Usage.md](docs/Usage.md).

## 文档

- [docs/EP.md](docs/EP.md): EP 专用的接口和读数
- [docs/Usage.md](docs/Usage.md): 连接, 全部接口, 安装细节, 联机测试规则, 已知限制
- [docs/Helpers.md](docs/Helpers.md): `/eval` 里的帮手
- [docs/Input.md](docs/Input.md): 虚拟键鼠 (客户端)
- [docs/Campaign.md](docs/Campaign.md): 测试战役和测试存档
- [docs/Experience.md](docs/Experience.md): 常见的坑
- [docs/Recipes/](docs/Recipes/README.md): 现成的做法
- [tools/examples/](tools/examples/README.md): 回归测试示例
