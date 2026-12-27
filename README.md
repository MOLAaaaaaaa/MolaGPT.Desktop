# MolaGPT Desktop

<p align="center">
  <img src="docs/images/readme/logo.png" alt="MolaGPT Desktop" width="96" />
</p>

<p align="center">
  <strong>MolaGPT 的 Windows 桌面客户端</strong>
</p>

<p align="center">
  <a href="https://chatgpt.wljay.cn">MolaGPT Web</a>
  ·
  <a href="https://linux.do/">LINUX DO 论坛</a>
  ·
  <a href="https://github.com/MOLAaaaaaaa/MolaGPT.Desktop/releases/latest">下载 Windows 版</a>
  ·
  <a href="https://chatgpt.wljay.cn/v2/clients/">界面预览</a>
  ·
  <a href="https://github.com/MOLAaaaaaaa/MolaGPT.Mobile">MolaGPT Mobile</a>
  ·
  <a href="./LICENSE">License</a>
</p>

MolaGPT Desktop 支持多模型对话、文档编辑、数据分析和图像创作。你可以在标题栏切换 **Chat** 和 **Work**，选择跨设备同步的云端对话，或让本机运行的 Agent 使用桌面工具。

| 模式 | 适合的任务 | 模型与数据 |
| --- | --- | --- |
| **MolaGPT Chat** | 跨设备对话、联网检索、用 [MolaGPT Slides](#molagpt-slides) 制作和编辑 PPT | 登录 MolaGPT 账号使用。开启同步后，可在网页、电脑和手机上继续对话 |
| **MolaGPT Work** | 处理本地文件、运行 Python、操作浏览器或用 [Computer Use](#computer-use) 控制桌面应用 | 使用账号提供的 Work 模型，或接入自己的模型服务（BYOK）。对话和工作目录保存在本机 |

![MolaGPT Desktop 主界面](docs/images/readme/main.png)

## 开始使用

从 [Releases](https://github.com/MOLAaaaaaaa/MolaGPT.Desktop/releases/latest) 下载 Windows x64 安装包。支持 Windows 10 1809 及以上版本和 Windows 11。安装包内含 .NET 运行时，画布需要 Microsoft Edge WebView2 Runtime。当前安装包未签名，首次运行时 Windows SmartScreen 可能会提示。

* **登录 MolaGPT 账号**后，可以查看可用模型、账号额度和用量。选择 Chat 开始对话，或切换到 Work 使用本地工具。
* **使用自己的 API Key** 时，在「设置 → 模型服务」中添加服务，填写接口地址、API Key 和模型，然后在 Work 中选择该模型。

首次使用 Work 时，按提示下载 Pi Agent 运行环境。需要运行 Python 时，在「设置 → 代码与文件」中一键配置或指定已有的解释器。Work 的工具在本机执行，模型请求会发往所选服务，可能包含任务所需的文件内容或窗口截图。

## 核心能力

### MolaGPT Slides

在 **Chat** 新建对话时点击输入框下方的「制作 PPT」，或在输入框的「更多工具」中打开，输入主题、受众和要求即可生成演示文稿。新对话中可以先选设计风格，也可以让 MolaGPT 自动选择。制作、导入和个人设计功能按账号权限开放。

生成后，可以直接修改文字、替换图片、增删页面或填写演讲者备注。点击「让 MolaGPT 修改」时，可以选择修改**选中的元素、当前页或整份文稿**。例如，选中一页里的三段文字，要求「保留数字和单位，把每段压缩为一句话」。

从侧边栏打开「我的演示文稿」，可以继续编辑已有文稿，或导入 PPTX。经常使用同一套模板时，可以将它保存为个人设计风格，下次制作时沿用其中的标识和固定装饰。

编辑器支持从当前页放映、下载 PPTX，也可以在「版本记录」中恢复或单独下载历史版本。

### Computer Use

在「设置 → 计算机使用」中点击「下载并启用」，然后在 **Work** 中选择支持工具调用的模型。计算机使用（Beta）支持账号提供的 Work 模型和自行接入的 BYOK 模型。

例如，你可以在 Word 里继续写周报，让 MolaGPT 在后台把会议纪要中的负责人和截止日期填入 Excel，再起草一封跟进邮件。[观看 30 秒演示](https://chatgpt.wljay.cn/v2/clients/assets/desktop/computer-use-v10.mp4)

模型优先在后台操作目标窗口。你可以通过浮条暂停任务，手动修改后继续，也可以随时停止。识别到发送、支付等敏感操作时，即使开启了完全权限，仍会请求确认。在「设置 → 计算机使用」中可以查看操作时间、应用和结果。

### 多模型与 BYOK

Work 的模型选择器会标出每个模型是否支持推理、工具调用和图片输入。可以在账号模型与 BYOK 服务之间切换，也可以登录 ChatGPT 账号使用已授权的套餐。

BYOK 支持 OpenAI 兼容、Anthropic、Gemini 和 OpenAI Responses 四种协议，可接入官方服务、自建服务或 OpenRouter、New API、LiteLLM 等网关。选择「MolaGPT API」预设时，客户端可以通过已登录的账号获取密钥和可用模型。

* 自定义请求头和请求参数覆写
* 按模型声明上下文窗口，以及视觉、工具调用、推理和图像编辑能力
* 多种推理参数格式（OpenAI Effort、Anthropic Adaptive / Budget、DeepSeek、Gemini、Qwen 等）和强度档位
* Temperature、Top-p 等生成参数，可按角色单独配置

模型价格可以一键获取，也可以手动填写。每条回答下方会显示首字延迟、Token 用量、本次费用和输出速度，对话顶部显示累计花费。

### 对话、语音与划词

* 点击输入框旁的麦克风开始**语音输入**，边说边转写。可在「设置 → 对话 → 语音输入」中选择 MolaGPT 官方服务或填写自己的豆包 API Key。
* 在消息中选中一段文字，右键选择「**引用**」，针对这段内容继续提问。
* 在设置中启用**划词助手**并选择模型。在其他应用中选中文字即可翻译、解释或提问，也可以在结果窗口继续对话。原文可编辑时，可以用译文替换选区。

消息内容支持常用 Markdown 结构，包括标题、列表、引用、表格、分隔线和链接。代码块带有语法高亮，LaTeX 公式可直接在会话中渲染，图片附件、生成图片和工作目录中的图片可以打开预览。

思考过程和工具调用会显示当前状态、输入摘要、结果和错误信息，完成的思考过程可以设为自动收起。流式输出可以选择开启逐字渐显的动画效果。

可以编辑提问和回答、停止生成、续写或重试，在不同回答版本之间切换，也可以从任意一条消息建立分支对话。新对话会自动生成标题。回答完成后还可以按「文本替换」中的规则自动处理文字，支持正则表达式。

侧边栏支持按标题和消息内容搜索对话，本地对话和云端对话均可搜索。发送前可以裁剪或标注图片附件。

![对话页面](docs/images/readme/chat.png)

### 可视化回答与画布

开启「可视化回答」后，模型可以直接在正文中输出可交互的小组件，与文字混排：

* **函数图像**：带参数滑块，支持缩放和拖动
* **图表**：折线、柱状、面积、散点和饼图，图例可点选，悬停读数
* **数据表**：可排序、搜索、翻页，并能导出 CSV
* **指标卡片**：带涨跌标记和历史走势小图
* **卡片网格**：条目卡片，可按标签筛选

![可视化回答](docs/images/readme/visuals.png)

更完整的产物会以卡片形式出现在消息中。HTML 网页、SVG 图形、Mermaid 图和 CSV 表格可以在右侧画布中打开，查看源码、编辑并直接运行；网页类产物开始生成时，画布也可以自动打开。画布运行在隔离的 WebView2 环境中，页面可以引用常用 CDN 上的前端库，在国内网络下会自动使用镜像。

画布内容可以标注并作为图片附件发送到对话中。

![画布](docs/images/readme/canvas.png)

### Work 与本地工具

每个 Work 对话都有自己的工作目录。根据当前模型和设置，模型可以在对话中按需：

* 运行 Python 代码，清洗数据、绘制图表，生成 Excel、Word、PDF 或 PowerPoint 文件
* 用 Read、Glob、Grep 读取、查找和搜索本地文件
* 联网搜索和阅读网页，并在回答中标注引用来源。模型服务支持内置搜索时，可按对话选择搜索来源
* 调用图像生成与图像编辑服务
* 借助视觉模型理解图片，让不支持图片输入的模型也能看图
* 调用 MCP 服务器（Streamable HTTP）提供的外部工具

Python 执行可以在设置中一键配置独立的 Python 运行环境，也可以指定自己的解释器，并设置超时、输出上限、是否允许联网，以及导入与路径的放行、拦截规则。

在「设置 → 任务与子代理」中，可以让模型把相互独立的任务分给子代理，也可以设置后台任务结束后是否自动继续回答。输入框右下角显示上下文占用，支持手动压缩，接近上限时也会自动压缩。

![联网搜索与引用来源](docs/images/readme/search.png)

### 权限与审批

在 Work 输入框左下角切换按需审批、自动审批和完全权限。自动审批使用单独配置的审批模型，未设置时转为人工确认。可在「设置 → 权限与审批」中按工具调整权限，查看和撤销「始终允许」的授权。

**完全权限仅在本次启动期间有效**，允许工具读写工作目录以外的文件、运行代码和操作应用。删除或覆盖文件、安装 Python 包、浏览器下载及识别出的敏感操作仍需确认。

### 外部 Agent

在 Work 新建对话时，输入框上方可以选择 MolaGPT、Codex 或 Claude Code。选择 MolaGPT 后，账号模型和自行接入的模型共用一个模型菜单。使用 Codex 或 Claude Code 需要先在电脑上安装并登录。两者都可直接开始对话，也可从项目菜单选择本机项目，支持重新回答和从历史回答建立分支。MolaGPT 调用本机的官方命令行程序，使用其自身的账号和额度。

命令和文件改动在输入区审批，审批模式按对话设置。选择项目后会列出该文件夹近 60 天的终端会话，打开即可接续。安装状态可在「设置 → 外部 Agent」中查看。

### 浏览器使用

安装 [Kimi WebBridge](https://www.kimi.ai/zh-hans/products/kimi-webbridge) 浏览器扩展并启动本地服务后，MolaGPT Work 中的模型可以操作本机的 Chrome 或 Edge：打开页面、点击、填写表单、翻页收集信息，或读取登录后才能看到的内容。设置中的配置指引会带你完成连接。

浏览器操作在当前浏览器配置文件中进行，任务标签页会归入 MolaGPT 标签组，可以随时手动关闭。打开页面、点击、填写等操作按网站审批并可记住，下载、授权、支付等敏感操作每次都需要确认；网站允许与禁止名单、操作记录都可以在设置中查看。

### Agent Skills

客户端内置了一组可由本地工具执行的 Skills。模型会根据任务读取 Skill 说明和辅助脚本，用于更稳定地完成常见的文件、数据和网页工作。

内置 Skills 包括：

* 数据分析与可视化
* Word 文档读取与生成
* PDF 读取、生成和处理
* Excel 工作簿读取与生成
* PowerPoint 演示文稿处理
* 网页内容提取与 Markdown 转换
* 浏览器操作与 Windows 应用操作

设置中的技能页可以启用或停用内置 Skills，也可以导入包含 `SKILL.md` 的 ZIP 压缩包，或从技能目录加载自己的 Skill。Skill 需要模型能读取本地文件，开启 Python 执行或文件读取后才会生效；导入的 Skill 保存在当前 Windows 用户的数据目录中。

### 角色与氛围模式

角色分为两种模式。对话角色是常规助手，可以设置系统提示词（支持日期、模型、用户名等变量）、默认模型、工具和生成参数。氛围角色面向角色扮演：

* 导入和导出角色卡（JSON / PNG），兼容角色卡规范与 SillyTavern 格式
* 开场白与备选开场
* 角色世界书与共享世界书，按 Token 预算注入
* 用户身份，决定角色如何称呼你、把你当作谁
* 故事记忆，随对话推进自动整理剧情摘要

氛围对话与本地记忆相互隔离：既不读取记忆，也不会被整理进记忆。

### 记忆

MolaGPT Work 带有本地记忆系统。它会从对话中整理值得长期保留的信息、生成用户画像，并在需要时检索本机的历史对话。记忆以文件形式保存在本机，可以在设置中按主题查看和编辑，也可以设置整理所用的模型、记忆上限，以及是否允许写入密钥、证件号等敏感信息。输入框上的「记忆」开关可以让单个对话既不读取、也不留下记忆。

每个项目还有单独的项目记忆，保存已定的方案与原因、约定、进度和资料位置，供同一项目的后续对话使用，可以在项目设置中查看和编辑。

登录账号后，MolaGPT Chat 使用账号侧的个性化记忆 MolaGPT Tracks。你可以查看 MolaGPT 记住了什么，为每条记忆评分、修正或删除，并设置回复的语气偏好。

### 图像生成工作台

图像生成工作台可以单独选择图像服务，支持 OpenAI 图像接口（DALL·E、gpt-image）和对话补全出图（OpenRouter、nano-banana 等）两类接口。生成模式适合一次出图；对话模式会在最新结果上连续修改，适合逐步调整同一张图。工作台也可以载入底图进行编辑，并设置比例、风格和数量。

生成任务和历史图片保存在本地画廊中，可以预览、保存，或作为附件继续交给模型分析或编辑。支持工具调用的 BYOK 对话也可以直接调用配置好的图像服务。

![图像生成工作台](docs/images/readme/image-workbench.png)

### 远程控制

开启「远程控制」后，可以在手机或网页端继续本机的 MolaGPT Work、BYOK 和外部 Agent 对话，查看进度、发送消息和附件、处理审批、获取生成的文件，以及查看后台任务和子代理活动。对话和工具仍在电脑上运行。

手机可以通过配对码连接，设置中可以查看和取消已配对的设备。远程控制默认关闭。

![远程控制](docs/images/readme/remote-control.png)

### 设置与通知

在设置顶部搜索功能名称即可定位到对应选项，例如「划词助手」「联网搜索」或「计算机使用」。账号页提供资料库入口，可在浏览器中打开。

![设置](docs/images/readme/settings.png)

应用内的提示统一以横幅呈现，下载、同步等进度会在同一条横幅上原地更新；只有回答在后台完成时才会发送 Windows 系统通知。关闭窗口时可以选择最小化到系统托盘。

界面支持跟随系统、浅色和深色三种主题，以及 80%、100%、120%、140% 的文字大小，并适配 Windows 高 DPI 缩放。

## 本地数据

MolaGPT Desktop 默认将数据保存到当前 Windows 用户目录：

```text
%LocalAppData%\MolaGPT\
```

主要文件包括：

```text
molagpt.db      本地 SQLite 数据库
creds.json      本地加密凭据
attachments\    对话附件
python-tool\    各对话的工作目录
pi-sessions\    Agent 会话记录
memory\         本地记忆
project-memory\ 各项目的记忆
role-assets\    角色卡图片等资源
skills\         用户导入的 Agent Skills
canvas\         画布使用的 WebView2 数据
```

SQLite 数据库保存对话、消息、设置和模型服务配置。API Key 与登录凭据保存在本地加密凭据文件中。内置 Skills 随应用安装，用户导入的 Skills 保存在上述数据目录中。

Agent 运行环境和 Python 运行环境单独存放在以下目录：

```text
%LocalAppData%\MolaGPT Desktop\PiSidecar\
%LocalAppData%\MolaGPT Desktop\PythonRuntime\
```

## 项目结构

```text
MolaGPT.Desktop.sln
Directory.Build.props

src/
  MolaGPT.App/           Avalonia 应用入口、窗口、主题、消息渲染和画布
  MolaGPT.Core/          Provider 抽象、认证、SSE、Agent、工具、记忆与模型协议
  MolaGPT.Presentation/  Markdown 解析、可视化组件解析与平台无关的呈现模型
  MolaGPT.Services/      桌面应用服务与运行环境管理
  MolaGPT.Storage/       SQLite 仓储和本地凭据存储
  MolaGPT.ViewModels/    MVVM 状态和应用工作流
  skills/                随应用分发的内置 Agent Skills
```

## 构建

客户端基于 Avalonia 和 .NET 10 构建。安装 .NET 10 SDK 后，在仓库根目录运行以下命令。

```powershell
dotnet restore .\MolaGPT.Desktop.sln
dotnet build .\MolaGPT.Desktop.sln -c Debug
dotnet run --project .\src\MolaGPT.App -c Debug
```

Pi Agent 和 Python 运行环境均可在客户端内下载，无需自行构建。

## 许可证

MolaGPT Desktop 以 GNU General Public License v3.0 发布，详见 [LICENSE](LICENSE)。
