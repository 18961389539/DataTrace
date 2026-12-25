# DataTrace 标准化 REST API 与 Webhook 集成指南（V1）

## 1. 概述与 OpenAPI 文档

- **基础路径**：`/api/v1`
- **运行时 OpenAPI 规范**：`GET /openapi/v1.json`
- **静态规范文件**：[openapi-v1.json](./openapi-v1.json)
- **版本响应头**：所有 `/api/v1/*` 响应均返回：
  - `Api-Version: 1.0`
  - `X-Api-Supported-Versions: 1.0`

### 向后兼容演进规则
V1 契约仅允许增量追加可选字段，不删除、不重命名既有字段或改变现有语义；未来引入破坏性变更时将并行挂载 `/api/v2/*`，确保旧客户端不受影响。

---

## 2. 认证与权限范围（API Key / Bearer）

REST API 复用统一令牌存储，**不读取浏览器 Identity Cookie**。支持以下任一请求头传入令牌：

- `Authorization: Bearer <token>`
- `X-Api-Key: <token>`

### 权限范围（Scopes）

| Scope | 说明 | 兼容通用 Scope |
| --- | --- | --- |
| `records:read` | 查询采集记录与托盘会话 | `read` |
| `trace:read` | 查询产品数字档案与工艺路线 | `read` |
| `alarms:read` | 查询报警列表 | `read` |
| `alarms:write` | 批量接手报警 | `write` |
| `quality:read` | 查询质量异常单 | `read` |
| `quality:write` | 创建/关闭质量异常单 | `write` |
| `mes:read` | 查询 MES 出站队列状态 | `read` |
| `webhooks:manage` | 管理 Webhook 订阅与测试投递 | 无（需显式授予） |

### 角色字段裁剪
同一接口根据令牌绑定用户的角色返回不同粒度的字段：
- `Administrator`：返回完整字段（含 `sourceIp`、`auditDetail`、`plcEndpoint`、`plcAddress`、`diagnosticsRaw`、`operatorNotes`）。
- `Engineer`：返回工程与操作字段（隐藏 `sourceIp` 与 `auditDetail`）。
- `Operator`：返回基础字段与 `operatorNotes`（隐藏工程与审计字段）。
- `Viewer`：仅返回公开基础字段。

---

## 3. 游标分页（Cursor Pagination）

所有列表接口使用不透明 Base64Url 游标：
- 请求参数：`take`（默认 50，最大 100）、`cursor`（首页不传）。
- 响应结构：

```json
{
  "contractVersion": "1.0",
  "items": [ ... ],
  "total": 120,
  "take": 50,
  "nextCursor": "eyJWIjoxLCJTa2lwIjo1MH0",
  "hasMore": true
}
```

---

## 4. 写操作幂等键（Idempotency-Key）

所有 `POST` / `PUT` / `PATCH` / `DELETE` 写操作必须在请求头携带 `Idempotency-Key`（建议 UUID）：
- 缺失或超长（> 128 字符）返回 `400 Bad Request`。
- 相同 `Idempotency-Key` + 相同请求参数在 24 小时内重放原响应，并返回 `X-Idempotent-Replay: true`。
- 相同 `Idempotency-Key` + 不同请求参数返回 `409 Conflict`。

---

## 5. 常用接口示例（curl）

### 查询采集记录
```bash
curl -s "https://localhost:5001/api/v1/records?take=20&judgement=ng" \
  -H "X-Api-Key: dt_live_xxx"
```

### 产品追溯查询
```bash
curl -s "https://localhost:5001/api/v1/trace/products/SN-20261225-001" \
  -H "Authorization: Bearer dt_live_xxx"
```

### 批量接手报警（带幂等键）
```bash
curl -X POST "https://localhost:5001/api/v1/alarms/acknowledge" \
  -H "X-Api-Key: dt_live_xxx" \
  -H "Idempotency-Key: 9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d" \
  -H "Content-Type: application/json" \
  -d '{"ids":[101,102],"expectedVersion":0}'
```

### 创建质量异常单
```bash
curl -X POST "https://localhost:5001/api/v1/quality/incidents" \
  -H "X-Api-Key: dt_live_xxx" \
  -H "Idempotency-Key: 109156be-c4fb-41ea-b1b4-efe1671c5836" \
  -H "Content-Type: application/json" \
  -d '{"monthKey":"202612","recordId":101,"title":"尺寸超差","description":"OP20 连续超限","severity":"High","expectedVersion":0}'
```

### 查询 MES 出站状态
```bash
curl -s "https://localhost:5001/api/v1/mes/outbox/status" \
  -H "X-Api-Key: dt_live_xxx"
```

---

## 6. Webhook 事件与签名校验

### 支持的事件类型
- **报警**：`alarm.triggered`、`alarm.acknowledged`、`alarm.resolved`
- **质量异常**：`quality_incident.created`、`quality_incident.updated`、`quality_incident.closed`
- **MES 状态**：`mes.outbox.sent`、`mes.outbox.booked`、`mes.outbox.accepted`、`mes.outbox.rejected`、`mes.outbox.dead_letter`

### 注册 Webhook 订阅
```bash
curl -X POST "https://localhost:5001/api/v1/webhooks/subscriptions" \
  -H "X-Api-Key: dt_live_xxx" \
  -H "Idempotency-Key: 6ec0bd7f-11c0-43da-975e-2a8ad9ebae0b" \
  -H "Content-Type: application/json" \
  -d '{
    "name": "MES Alarm Receiver",
    "targetUrl": "https://mes.example.local/webhooks/datatrace",
    "eventTypes": ["alarm.*", "quality_incident.*", "mes.outbox.*"],
    "secret": "your-hmac-secret",
    "enabled": true,
    "maxRetries": 5,
    "timeoutSeconds": 10
  }'
```

### C# HMAC-SHA256 验签示例
投递请求头包含：
- `X-DataTrace-Event`: 事件类型
- `X-DataTrace-Delivery`: 事件唯一 ID（可用于接收端幂等去重）
- `X-DataTrace-Signature`: `sha256=<lowercase_hex>`

```csharp
using System.Security.Cryptography;
using System.Text;

static bool VerifySignature(string rawBody, string secret, string signatureHeader)
{
    var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(rawBody));
    var expected = $"sha256={Convert.ToHexString(hash).ToLowerInvariant()}";
    return CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(expected),
        Encoding.UTF8.GetBytes(signatureHeader));
}
```
