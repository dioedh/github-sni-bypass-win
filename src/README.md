# 源码说明

- `src/ghrp/`：Go 本机 TLS 反代源码。构建：`go build -trimpath -ldflags "-s -w" -o ghrp.exe .`
- `src/tray/TrayApp.cs`：托盘程序源码；`tray/boot.ps1` 为登录启动脚本。
- `scripts/`、`lib/`：安装、服务、hosts、证书与网络探测脚本。
- `conf/`：受管域与反代参数；`conf/config.conf` 中的 `GIST_TOKEN` 默认留空，不入库任何令牌。
- 运行数据、CA 私钥、日志、编译产物与安装包不进入源码仓库，见 `.gitignore`。