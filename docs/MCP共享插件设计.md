# MCP 共享插件设计

插件 id `mcp-share`（`plugins/McpShare`）。用户说明见插件 [README](../plugins/McpShare/README.md)，本文记录设计取舍。

## 1. 参考：CC Switch 怎样读取 MCP

依据 farion1231/cc-switch 源码 `src-tauri/src/mcp/`、`services/mcp.rs`：

- 它不连接 MCP 服务器，只读写各 AI 应用的配置文件（Claude Code `~/.claude.json` 的 `mcpServers`、Codex `~/.codex/config.toml` 的 `[mcp_servers.*]`、Gemini `~/.gemini/settings.json` 等）。
- 总表存在 SQLite，每个应用一个启用开关。勾选时把这一条写进该应用的配置，同名项整体替换。
- “从应用导入”只读不写。没有文件监视，打开页面或操作时才重新读取。

本插件沿用“适配器读写配置”，另外补上：文件监视、真正连接 MCP 读取工具与延迟、跨设备发布与挂载。

## 2. 结构

```text
Apps/   各应用配置适配器（JSON 用 JsonNode 保留未知字段；Codex 用 MiniToml 只改 [mcp_servers.<名>] 表）、AppConfigWatcher
Http/   最小 HTTP/1.1（HttpReader、chunked / SSE 流式转发）、GatewayServer（经宿主网关接入）、TcpListenerSet（仅 127.0.0.1 挂载）、HttpProxy（改写 Host / Origin）
Mcp/    JSON-RPC、StreamableHttpServer（stdio / CLI → HTTP）、StdioSession、McpClient（探测，含旧 SSE 传输）、StdioBridge
Cli/    CliCatalog（检测）、CliRunner、CliBackend（run / help 工具）
Net/    Catalog（目录协议，服务名 mcp-share）、Gateway（经宿主网关发布、挂载、目录）
McpShareApp*.cs  状态、访问控制、界面
```

## 3. 关键取舍

- **按 HTTP 转发而不是纯 TCP**：MCP SDK 对本机监听默认开启 DNS rebinding 防护，`Host: 10.x.x.x` 会被拒绝。代理逐个请求改写 `Host` / `Origin`，响应原样流式回传。不引入 Kestrel（ARCHITECTURE“依赖要克制”）。
- **端口**：插件不在虚拟 IP 上监听。目录用网关服务名 `mcp-share`，每个发布的服务用 `mcp-share.<id>`（id 由名称生成，只含小写字母、数字、`-`、`_`，不超过 48 个字符，同名时追加 `-2`，总长不超过网关的 64 字符）。对端连宿主 TCP 65000 先发服务名，宿主转到插件的 127.0.0.1 随机端口，真实来源地址取自网关转发头，访问控制与审计都用它。发现元数据与目录版本 `v` 为 2，目录里的服务给网关服务名而不是端口。宿主不支持网关（低于 2.0.14）时插件报错并且不监听；MCP 共享是网关之后才发布的插件，不保留旧端口。挂载在本机 127.0.0.1 上从 65001 起分配（不占 65000）。
- **stdio 会话**：每个 `Mcp-Session-Id` 一个进程。服务器发出的通知 / 请求交给仍在等待的 POST 事件流，否则交给 GET 流，都没有时暂存。
- **身份**：设备 ID 来自发现服务（`meta.id`），按来源虚拟 IP 对应；自报的 ID 与发现结果不符时不采用。没有插件的设备按 IP 识别。信任边界与文件分享相同，即虚拟网已由网络密钥隔离。
- **同意**：直接访问的 MCP 请求最多等 25 秒，目录里的“申请”最多等 60 秒；同一设备和服务的请求合并成一次确认。用户拒绝后 60 秒内不再询问。
- **写入应用**：只改指定名称的条目，每个文件第一次修改前备份。被外部工具移除时不自动写回，避免与 CC Switch 来回覆盖。
- **组网服务写入应用**：总是先挂载到 127.0.0.1，配置不随对方 IP 变化。Claude Desktop 只支持 stdio，写成 `--stdio-bridge`。
- **远程管理**：只有本机在“设置”中勾选的设备可以调用 `/v1/manage`，这些设备同时可使用全部服务。
- **CLI**：整个工具开放，不设子命令白名单，因为工具由用户自己选择。仍走访问控制，并记录审计日志 `audit.log`。

## 4. 未做

- 不读取 CC Switch 自己的 SQLite 总表：需要引入 SQLite 依赖。只启用在 CC Switch 里、没有写进任何应用的条目，本插件看不到。
- 不转发 HTTPS 服务：互联网服务各设备本来就能直接访问。

## 5. 测试

- `McpShare*Tests.cs`：配置读写、HTTP/SSE、代理、stdio 会话、CLI、目录与访问控制；`McpShareGatewayTests` 用两个 `GatewayTestNode`（127.0.0.1 / 127.0.0.2）验证目录与服务经宿主网关互通。
- `McpShareEndToEndTests.cs`：两个插件进程经真实管道协议互通的完整流程，设 `MCP_SHARE_E2E=1` 时运行（假宿主内置真实网关）。
