# UR家宽优选

URnetwork 住宅 IP 自动筛选工具（Windows）。

URnetwork 是一个 P2P 住宅代理网络，出口 IP 来自普通用户贡献的家庭宽带。免费账号可以创建代理，但池子里机房 IP、死节点占多数，手动"建代理 → 测出口 → 查运营商 → 查纯净度 → 不合格就删"非常费时。本工具把这套流程自动化：按你设定的地区、运营商和 IP 质量条件反复筛选，直到找到合格的家宽 IP，并生成各种客户端可直接使用的配置。

> 本项目与 URnetwork 官方无关。

---

## 两个版本

| 版本 | 文件 | 说明 |
|---|---|---|
| 程序版（推荐） | `UR家宽优选.exe`（在 Releases 下载） | 图形界面，单文件免安装，功能完整 |
| 脚本版 | `ur-gacha.ps1` + `ur-gacha.bat` | PowerShell 脚本，双击 `ur-gacha.bat` 出菜单，功能较少 |

---

## 程序版功能

- **账号**：用 ur.io 授权码或 API Key 添加账号；支持**多个账号并行筛选**，每个账号独立的代理槽和创建频率，共用一份候选队列。自动识别免费版 / Pro 的槽位上限。
- **地区与运营商**：国家列表实时读取；内置 24 个国家的主流家宽运营商并标注推荐；可按州 / 省筛选；美国会按运营商覆盖州优先尝试。
- **IP 检测网站（可多选）**：
  - ip-api.com（基础，必选）：运营商、ASN、机房识别
  - IPPure（推荐）：欺诈分、住宅、原生（经代理检测出口本身）
  - Scamalytics（推荐）：欺诈分、5 个黑名单、代理标记
  - ping0.cc：IP 类型、风控值、原生（常触发人机验证，被拦时自动跳过）
  - proxycheck.io：代理识别、IP 类型、风险分（免费额度约每日 100 次）
- **IP 质量条件**：家宽、原生 IP、黑名单干净、不被识别为代理、纯净度五档、延迟上限。
- **筛选流程**：固定运营商模式逐个绑定提供商（出口固定不轮换），先测出口、再查运营商、再测稳定性、最后查检测网站，合格后隔几秒复核出口不变才算合格。
- **预判跳过**：跳过信誉差、ID 连号批量部署的提供商；可选【跳过已用】跳过以前测过的提供商（不勾选则全部重测，删除过的 IP 也能再抽到）。
- **暂停与继续**：槽位用满时暂停，选择"使用，停止"或"放弃，继续跑"；多槽位时一直跑到全部占满，也可随时停止并保留已有结果。
- **结果报告**：仿 IP 检测报告样式，含评分条、IP 属性、ASN / 运营商、各检测网站分项结果；14 种可直接复制的连接参数（地址:端口:用户名:密码、http 链接、v2rayN、Clash / Mihomo、sing-box、Surge、Loon、Quantumult X、Xray、curl 等）。
- **一键导入客户端**：Clash Party、Clash Verge Rev、FlClash、Clash for Windows、Hiddify、Karing（URL Scheme 唤起）；通用"复制订阅链接"；v2rayN 链接；Clash Party 覆写（保留原机场订阅，只让指定网站走家宽）。
- **我的代理**：查看所有账号下的代理，检测当前出口（顺便刷新 30 天闲置计时）、查看参数、删除、按提供商 ID 重新固定。
- **其他**：浅色 / 深色主题；日志分级与筛选；结果自动保存为 txt / yaml / v2rayN 文件。

---

## 运行环境

- Windows 10 / 11
- .NET Framework 4.8（Windows 自带）
- Microsoft Edge（Windows 自带，界面用 Edge 的应用窗口模式显示）

---

## 使用方法（程序版）

1. 从 Releases 下载 `UR家宽优选.exe`，双击运行。首次运行如果 Windows 提示"已保护你的电脑"，点"更多信息 → 仍要运行"（程序未做数字签名）。
2. **第 1 步 账号**：点"打开 ur.io 设置页"，在网页上生成授权码（5 分钟内有效），粘贴后点"授权"。也可以直接填 API Key。需要多账号并行就继续"添加账号"。
3. **第 2～5 步**：选国家 / 州、运营商、检测网站和质量条件。推荐检测网站选 IPPure + Scamalytics。
4. **第 6 步 运行方式**：一般用"固定运营商"。
5. 点"开始筛选"，下方日志显示过程，合格结果显示在右侧。
6. 在结果卡片点"一键导入"送到客户端，或复制需要的参数格式。

直连 `api.bringyour.com` 不通时，在"设置"里填本地代理端口（如 `127.0.0.1:7890`）。

---

## 数据与隐私

| 数据 | 位置 | 说明 |
|---|---|---|
| 账号 API Key | `%LOCALAPPDATA%\URGacha\accounts.json` | 用 Windows DPAPI 加密，仅当前 Windows 用户可解密 |
| 脚本版兼容 Key | `%USERPROFILE%\.ur-gacha\api_key.txt` | 第一个账号的 Key（明文），供脚本版读取 |
| 结果记录、设置、提供商缓存 | `%LOCALAPPDATA%\URGacha\` | 本地使用记录 |
| 导出的结果文件 | exe 同目录下的 `UR家宽优选结果\` | **含代理 token，不要外传** |

- 界面和日志中账号只显示为"账号1 / 账号2"和打码名称（如 `sa******`）。
- 代理 token 在界面上默认遮挡，复制时为完整内容。
- 程序只在 `127.0.0.1` 上开本地服务，接口带随机密钥并校验 Host，其他网页无法调用。

---

## 从源码编译

只需要 Windows 自带的 .NET Framework 编译器，无需安装任何东西：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File exe-src\build.ps1
```

输出 `UR家宽优选.exe` 到仓库根目录。

### 字体子集（可选）

界面字体是打包进 exe 的思源柔黑子集（`exe-src\font-n.woff2`、`font-m.woff2`），只包含源码里用到的字。修改界面文字新增了汉字时，重新生成子集后再编译：

```powershell
# 需要 Python + fonttools + brotli，以及 Resource Han Rounded CN 字体（RHR-CN-*.7z 解压）
powershell -NoProfile -ExecutionPolicy Bypass -File exe-src\make-fonts.ps1 -Python <python.exe 路径> -FontDir <字体目录>
```

不重新生成也能编译，缺少的字会回退为微软雅黑显示。

---

## 项目结构

```
├── README.md
├── ur-gacha.ps1 / ur-gacha.bat     脚本版
└── exe-src/                        程序版源码
    ├── Program.cs                  入口、本地 HTTP 服务、接口路由、Edge 应用窗口
    ├── Engine.cs                   多账号、筛选引擎（协调线程 + 每账号工作线程）、我的代理
    ├── Net.cs                      HTTP、经代理探测出口（CONNECT 隧道）、URnetwork 接口、各检测网站
    ├── Util.cs                     JSON、设置、提供商缓存、结果存储、导出格式与文档
    ├── index.html                  界面（单文件，打包进 exe）
    ├── build.ps1                   编译脚本（含图标生成）
    ├── make-fonts.ps1              字体子集生成脚本
    ├── icon.png / app.ico          图标
    ├── font-n.woff2 / font-m.woff2 字体子集
    ├── FONT-LICENSE-OFL.txt        字体许可证
    └── test/SelfTest.cs            自测程序（只读，需已登录账号）
```

### 技术要点

- C# 5 / .NET Framework 4.8，用系统自带 `csc.exe` 编译，单个 exe 约 500 KB。
- 界面是打包在 exe 里的 HTML，由内置的本地 HTTP 服务提供，用 Edge `--app` 模式打开；关闭窗口后程序自动清理未确认的代理并退出。
- 出口探测自己实现 HTTP CONNECT 隧道并抢先发送 `Proxy-Authorization`，可精确计时。
- 用到的 URnetwork 接口：`/auth/code-login`、`/account/api-key`、`/network/user`、`/network/provider-locations`、`/network/find-providers2`、`/network/auth-client`、`/network/remove-client`、`/network/proxies`。

---

## 已知限制

- 免费账号同时只能有 1 个代理，每分钟最多创建 5 个；Pro 为 20 个 / 每分钟 20 个。
- 出口 IP 并非独占：同一提供商的家宽也可能被其他 URnetwork 用户使用。提供商下线或家宽换 IP 后出口会变，可按提供商 ID 重新固定。
- 代理连续 30 天未使用会被服务端永久停用，请定期在"我的代理"里检测出口。
- ping0.cc 经常对程序请求弹出人机验证，此时该项自动跳过。
- "复制订阅链接"导入已在 Clash Party 上实测可用；URL Scheme 一键唤起按各客户端公开的协议实现，在 Clash Party 上实测未成功（推测因客户端以管理员身份运行、收不到普通权限程序的唤起请求），其他客户端未实测。唤起无效时请改用"复制订阅链接"。
- 手机客户端无法一键导入（手机访问不到电脑上的本地地址）。

---

## 免责声明

- 本工具仅供学习研究和个人合法用途，使用者需自行遵守 URnetwork 服务条款及所在地法律法规。
- 使用多个免费账号叠加额度可能被视为绕过免费限制，存在账号被封禁的风险，请自行评估。
- 作者不对使用本工具造成的任何损失负责。

---

## 第三方许可

- 界面字体：[Resource Han Rounded](https://github.com/CyanoHao/Resource-Han-Rounded)（思源柔黑），SIL Open Font License 1.1，见 `exe-src/FONT-LICENSE-OFL.txt`。发布的 exe 内嵌该字体子集。

## License

待定。
