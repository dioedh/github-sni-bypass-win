# GitHub SNI Bypass（电脑版）

把手机端 [github-sni-bypass](https://github.com/dioedh/github-sni-bypass) 的思路搬到 Windows：
**只对 GitHub 域名的 TLS ClientHello 做分片**，绕开 SNI 阻断，其余流量一律不碰。
不设系统代理、不装证书、不改路由表。

- 系统要求：Windows 10 / 11 64 位，安装需管理员权限
- 安装位置：`D:\实用软件\GitHubSNI-Bypass`

## 为什么不是把手机模块直接改个壳

手机模块靠 `iptables NAT OUTPUT REDIRECT` 把 GitHub 网段的 443 劫持给 `ciadpi`，而 `bin/ciadpi` 是
AArch64 的 ELF，Windows 既不能加载也不能用这套重定向。所以电脑版换成同一层思路的 Windows 实现：

| | 手机模块 | 电脑版 |
| --- | --- | --- |
| 接管方式 | iptables REDIRECT | WinDivert 内核层改包 |
| 分片引擎 | ciadpi | GoodbyeDPI 0.2.2 |
| 驱动 | 无 | WinDivert.dll + WinDivert64.sys（随包内置） |
| 交互 | KSU WebUI | 系统托盘 + 本地浏览器界面 |

## 功能

- **只作用于 GitHub**：`github-hosts.txt` 里的 37 个域名 443 端口，其它站点零影响
- **hosts 解污染与选路**：安装时并行实测候选节点；普通域名按延迟选，`codeload` 按真实下载吞吐选，`githubassets` 按固定优先顺序逐条抽样下载测吞吐，达不到阈值就回落到实测最稳的那条边缘；每个域名只钉一条，连通性连测通过才采用
- **后台自愈**：托盘按固定间隔实探主站 / API / raw，不通即重新钉选（带限频）；hosts 固定段被外部改动或删掉会自动补回
- **静默看门狗**：独立计划任务定期确认托盘存活，托盘被杀后自动清掉孤儿分片并重新拉起；启动宿主为 GUI 子系统，不会弹出控制台窗口
- **托盘常驻**：启动 / 停止 / 立即重启 / 重新选路 / 编辑域名清单 / 编辑启动参数 / 开机自启 / 打开日志 / 卸载
- **本地浏览器界面**：托盘双击或菜单首项用默认浏览器打开本地页面，桌面同时提供「界面」快捷方式；服务只绑 `127.0.0.1`，端口被占用时自动后延
- **日志有上限**：超过 2MB 自动轮转到 `运行日志.old.txt`
- **干净卸载**：停任务、杀进程、删 hosts 段、只卸载自己注册的 WinDivert 服务、删目录

## 安装

1. 下载 `GitHubSNI-Bypass-Setup.exe`，双击，UAC 点“是”
2. 装完右下角出现绿色圆形 G 图标即生效
3. 打开 https://github.com 验证

也可以解压 zip 包，右键 `install.bat` 以管理员身份运行。

卸载：托盘右键“卸载”，或“设置 → 应用”里卸载，或运行安装目录里的 `Uninstall.exe`。

## 界面与接口

界面是安装目录里的独立 `ui.html`，由托盘的本地服务提供，只监听回环地址：

```
http://127.0.0.1:18083/
/api/status    运行状态（版本、托盘与引擎 PID、hosts 条目、端口、启动参数）
/api/probe     现场探测
/api/log       运行日志
/api/act?do=start|stop|restart|repin|log|dir|ui|install
```

## 目录说明

```
app/                运行文件（安装包内置的就是这些）
  GitHubSNI-Tray.exe    托盘程序（无窗体，内置本地页面服务）
  ui.html               本地界面页面
  app.ico               图标
  goodbyedpi.exe        分片引擎
  WinDivert.dll/.sys    驱动
  github-hosts.txt      作用域名清单（37 个）
  github-cidr.txt       GitHub 网段
  参数.txt              引擎参数
  install.ps1           安装脚本，支持 -OnlyHosts 只重钉 hosts
  uninstall.ps1         卸载脚本
  watchdog.ps1          看门狗检查逻辑
  watchdog.vbs          看门狗静默启动器
  install.bat / uninstall.bat
  使用说明.txt
src/                源码
  Tray.cs               托盘程序
  Setup.cs              安装器（内嵌 payload.zip，支持 /install /s、/uninstall /s）
  IconMaker.cs          图标生成
  app.manifest          安装器提权清单
  make_payload.py       生成 payload.zip
  build.ps1             一键重建
```

## 自己构建

```powershell
# 需要 .NET Framework 4 的 csc（系统自带）
powershell -ExecutionPolicy Bypass -File src\build.ps1
```

脚本会依次编译托盘、生成 payload、编译安装器，产物落在 `dist/`。

## 参数

默认：`-f 1+s -k 1+s -n -e 1 --auto`，可在托盘“编辑启动参数”里改 `参数.txt`，保存后数秒内自动按新参数重启。

## 注意

- 与其它接管网络的软件（VPN、加速器、部分防火墙）可能冲突，二选一
- 浏览器开了“安全 DNS / DoH”并走 HTTP/3 时可能绕过分片，可关掉该选项或禁用 QUIC
- 线路对部分 GitHub 边缘存在随机黑洞与随机限速，选路只能挑当下实测最稳的一条，无法突破线路本身的上限
- 仅供学习与自用，请遵守当地法律法规与 GitHub 服务条款

## 上游与致谢

- 思路与手机模块：[dioedh/github-sni-bypass](https://github.com/dioedh/github-sni-bypass)
- 分片引擎：[GoodbyeDPI](https://github.com/ValdikSS/GoodbyeDPI)
- 改包库：[WinDivert](https://github.com/basil00/WinDivert)
