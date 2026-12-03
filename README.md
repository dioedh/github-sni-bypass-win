# GitHub SNI Bypass（电脑版）

把手机端 [github-sni-bypass](https://github.com/dioedh/github-sni-bypass) 的思路搬到 Windows：
**只对 GitHub 域名的 TLS ClientHello 做分片**，绕开 SNI 阻断，其余流量一律不碰。
不设系统代理、不装证书、不改路由表。

- 当前版本：**v1.3.2**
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
| 界面 | KSU WebUI | 无界面，仅系统托盘 |

## 功能

- **只作用于 GitHub**：`github-hosts.txt` 里的 37 个域名 443 端口，其它站点零影响
- **hosts 解污染 + 选路**：安装时并行实测所有候选节点，普通域名按延迟、`codeload` 按真实下载吞吐选最快且内容校验通过的地址；每个域名只钉一条，raw / gist / 头像这类 Fastly 边缘钉前连测 3 次全过才采用，避免随机分到已失效边缘
- **自愈**：托盘每 60 秒实探主站 / API / raw，不通立即重钉 hosts（3 分钟内最多一次）；每分钟核对 hosts 固定段，半段或整段被删自动补回；看门狗每分钟确认托盘存活，杀掉托盘 1 分钟内拉起；右键也可手动“重新选路”
- **托盘常驻**：启动/停止、立即重启、编辑域名清单、编辑启动参数、开机自启、卸载
- **日志有上限**：超过 2MB 自动轮转到 `运行日志.old.txt`
- **干净卸载**：停任务、杀进程、删 hosts 段、只卸载自己注册的 WinDivert 服务、删目录

## 安装

1. 下载 `GitHubSNI-Bypass-Setup.exe`，双击，UAC 点“是”
2. 装完右下角出现绿色圆形 G 图标即生效
3. 打开 https://github.com 验证

也可以解压 `GitHubSNI-Bypass-v1.3.2-win64.zip`，右键 `install.bat` 以管理员身份运行。

卸载：托盘右键“卸载”，或“设置 → 应用”里卸载，或运行安装目录里的 `Uninstall.exe`。

## 目录说明

```
app/                运行文件（安装包内置的就是这些）
  GitHubSNI-Tray.exe    托盘程序（无窗体）
  goodbyedpi.exe        分片引擎
  WinDivert.dll/.sys    驱动
  github-hosts.txt      作用域名清单（37 个）
  github-cidr.txt       GitHub 网段
  参数.txt              引擎参数
  install.ps1           安装脚本，支持 -OnlyHosts 只重钉 hosts
  uninstall.ps1         卸载脚本
  install.bat / uninstall.bat
  使用说明.txt
src/                源码
  Tray.cs               托盘程序
  Setup.cs              安装器（内嵌 payload.zip，支持 /install /s、/uninstall /s）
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

默认：`-f 1+s -k 1+s -n -e 1 --auto`，可在托盘“编辑启动参数”里改 `参数.txt`，保存后 3 秒内自动按新参数重启。

## 注意

- 与其它接管网络的软件（VPN、加速器、部分防火墙）可能冲突，二选一
- 浏览器开了“安全 DNS / DoH”并走 HTTP/3 时可能绕过分片，可关掉该选项或禁用 QUIC
- 仅供学习与自用，请遵守当地法律法规与 GitHub 服务条款

## 上游与致谢

- 思路与手机模块：[dioedh/github-sni-bypass](https://github.com/dioedh/github-sni-bypass)
- 分片引擎：[GoodbyeDPI](https://github.com/ValdikSS/GoodbyeDPI)
- 改包库：[WinDivert](https://github.com/basil00/WinDivert)

## 更新记录

版本号规则：每段一位 0-9，满 9 进位（1.1.9 → 1.2.0 → 1.3.0）。

- v1.3.2：钉 hosts 改为“每域名单条 + 3×3 严格验证”；托盘实探缩到 60 秒，单次失败即重钉（3 分钟限频）
- v1.3.1：hosts 半段删除（缺结束标记）改用索引清理，修掉重钉后条目越积越多
- v1.3.0：去掉 raw 双地址冗余（一条失效就有一半请求被分到黑洞），改单条最优
- v1.2.9：hosts 固定段完整性巡检，被外部删除后约 20 秒补回
- v1.2.8：日志轮转后重建主档，修掉“打开日志”提示文件不存在
- v1.2.7：raw 边缘加固
- v1.2.6：托盘“退出”写 stop.flag，看门狗不再拉起
- v1.2.5：参数文件非法内容回退默认参数并记日志
- v1.2.4：新增独立看门狗任务，托盘被强杀后自动拉起并清孤儿分片
- v1.2.3：修计划任务重复周期序列化非法导致任务没注册
- v1.2.2～1.2.0：hosts 被占用时友好退出、探测判定放宽
- v1.1.9～v1.1.6：api 限流误判、raw 卡死、hosts 写空、并行探测失效、跨域跳转误杀、codeload 按吞吐选路等
