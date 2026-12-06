# MCP 共享插件设计

插件 id `mcp-share`（`plugins/McpShare`）。用户说明见插件 [README](../plugins/McpShare/README.md)，本文记录设计取舍。

## 1. 参考：CC Switch 怎样读取 MCP

依据 farion1231/cc-switch 源码 `src-tauri/src/mcp/`、`services/mcp.rs`：

- 它不连接 MCP 服务器，只读写各 AI 应用的配置文件（Claude Code `~/.claude.json` 的 `mcpServers`、Codex `~/.codex/config.toml` 的 `[mcp_servers.*]`、Gemini `~/.gemini/settings.json` 等）。
- 总表存在 SQLite，每个应用一个启用开关。勾选时把这一条写进该应用的配置，同名项整体替换。
- “从应用导入”只读不写。没有文件监视，打开页面或操作时才重新读取。

本插件沿用“适配器读写配置”，另外补上：文件监视、真正连接 MCP 读取工具与延迟、跨设备共享与挂载。

## 2. 结构

```text
Apps/   各应用配置适配器（JSON 用 JsonNode 保留未知字段；Codex 用 MiniToml 只改 [mcp_servers.<名>] 表）、AppConfigWatcher
Http/   最小 HTTP/1.1（HttpReader、chunked / SSE 流式转发）、TcpListenerSet、HttpProxy（改写 Host / Origin）
Mcp/    JSON-RPC、StreamableHttpServer（stdio / CLI → HTTP）、StdioSession、McpClient（探测，含旧 SSE 传输）、StdioBridge
Cli/    CliCatalog（检测）、CliRunner、CliBackend（run / help 工具）
Net/    Catalog（65000 目录协议，经主程序网关或直接监听）、Gateway（组网监听、挂载、目录监听）
McpShareApp*.cs  状态、访问控制（信任网络与接受的设备）、界面
```

## 3. 关键取舍

- **按 HTTP 转发而不是纯 TCP**：MCP SDK 对本机监听默认开启 DNS rebinding 防护，`Host: 10.x.x.x` 会被拒绝。代理逐个请求改写 `Host` / `Origin`，响应原样流式回传。不引入 Kestrel（ARCHITECTURE“依赖要克制”）。
- **端口**：目录固定 65000。主程序有统一端口网关（3.0.0 起）时目录在网关登记为 `mcp-share`，对端连 65000 先发前导一行（发现里有网关端口时用 `McpClient.GatewayHttp`），插件不在虚拟 IP 上监听目录；旧主程序上插件自己监听 65000。只有发布的服务是统一端口的例外：AI 应用要直接连对方的 `虚拟 IP:端口`，所以服务在虚拟 IP 上自己监听；各服务在可设置的组网端口段（默认 65001–65535）内分配，HTTP 服务原端口在段内时沿用；原服务监听通配地址且端口相同时不转发。
- **stdio 会话**：每个 `Mcp-Session-Id` 一个进程。服务器发出的通知 / 请求交给仍在等待的 POST 事件流，否则交给 GET 流，都没有时暂存。
- **只在完全信任的网络中共享**（1.6.0 起，取代 1.1.0–1.5 的按设备配对）：来源地址属于本机信任的运行中网络（`HostNetworkStatus.trusted`）、且本机没有在“设备”里取消接受该设备（按发现服务 `meta.id` 认出）时放行，否则目录返回 `none` / `paused`、服务返回 403。不配对、不询问；“不接受”只在本机生效，同时不再读取、使用对方的服务。旧版本发来的 `/v1/pair` 在满足同样条件时直接回复成功，`X-EtMcp-Key` 不再使用（转给本机服务前仍会去掉）。Full Shell Access（1.7.0 起始终共享）例外：来自本机（回环或本机虚拟 IP）的请求必须带设置里的本机密钥 `X-EtMcp-Key`，本插件写进本机应用的 shell 条目（`http://127.0.0.1:<端口>/mcp`，绑定来源 `local-shell`）带着它；写入任何 shell 前在浮层里警告。本插件写进应用的组网条目与本机 shell 条目不算本机的 MCP，不在本机列表中显示、不再发布。
- **没有单独的发布**（1.2.0 起，与剪贴板共享相同）：各应用里的 MCP 与检测到的命令行工具都自动对应一个服务，信任网络中接受的设备即可使用。应用里暂时没有的服务只隐藏、不删除，重新出现时沿用原端口。Codex 自己的 `node_repl` 不列出。
- **工具读取**：启动时读取每个 MCP 的工具（最多 3 个同时进行），之后只在定义变化或手动刷新时重新读取；结果与读取中、失败都显示在列表行里，不用弹窗。工具栏“刷新”时一起重新读取（1.5.0 起没有单行刷新），组网服务带密钥直接连接对方服务读取。
- **写入应用**：只改指定名称的条目，每个文件第一次修改前备份。被外部工具移除时不自动写回，避免与 CC Switch 来回覆盖。
- **组网服务写入应用**：总是先挂载到 127.0.0.1，配置不随对方 IP 变化。只支持 stdio 的客户端写成 `--stdio-bridge`。
- **CLI**：整个工具开放，不设子命令白名单，因为工具由用户自己选择。仍需共享，并记录审计日志 `audit.log`。

## 4. 未做

- 不读取 CC Switch 自己的 SQLite 总表：需要引入 SQLite 依赖。只启用在 CC Switch 里、没有写进任何应用的条目，本插件看不到。
- 不转发 HTTPS 服务：互联网服务各设备本来就能直接访问。

## 5. 测试

- `McpShare*Tests.cs`：配置读写、HTTP/SSE、代理、stdio 会话、CLI、目录协议与信任网络下的访问控制（端到端测试 `MCP_SHARE_E2E=1`）。
- `McpShareEndToEndTests.cs`：两个插件进程经真实管道协议互通的完整流程，设 `MCP_SHARE_E2E=1` 时运行。
