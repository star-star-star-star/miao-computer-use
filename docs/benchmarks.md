# 延迟基准摘要

以下数据来自 Windows 11（`10.0.26100`）、96 DPI、.NET 8 Release 构建和自建 WinForms 测试窗口。测试不读取真实用户窗口。模型推理、网络上传和模型生成不包含在这些数字内。

复现命令：

```powershell
.\scripts\bench.ps1 -Iterations 25 -ActionIterations 12
```

## 小窗口（捕获尺寸 `626x413`）

| 场景 | 客户端往返 p50 | 服务端 p50 | 说明 |
| --- | ---: | ---: | --- |
| `list_windows` | 3.19 ms | 1.01 ms | 进程信息缓存后 |
| 缓存帧 JPEG 截图 | 7.99 ms | 4.48 ms | 图片约 18.5 KB |
| 缩放 JPEG `512x320` | 14.30 ms | 11.74 ms | GDI+ Bilinear 缩放 |
| PNG 截图 | 16.39 ms | 14.30 ms | 编码约 14 ms |
| 仅 UIA 树 | 289.09 ms | 287.24 ms | 13 个节点的 WinForms 窗口 |
| 坐标点击 → 稳定截图 | 93.14 ms | — | 点击约 4.25 ms，`quiet_ms=80` |
| 元素点击 → UIA 刷新 | 370.32 ms | — | 主要耗时在 UIA |
| 动画窗口强制新帧 JPEG | 39.60 ms | 37.53 ms | 等待下一帧 |

首次观测冷启动受 WGC 会话创建影响，约 300–1000 ms；后台预热可隐藏部分初始化开销。

## 较大窗口（捕获尺寸 `1010x633`）

| 场景 | 客户端往返 p50 | 服务端 p50 |
| --- | ---: | ---: |
| 缓存 JPEG | 10.85 ms | 7.90 ms |
| 缩放 JPEG `512x320` | 24.17 ms | 20.78 ms |
| PNG | 35.36 ms | 32.27 ms |
| 仅 UIA | 297.95 ms | 295.88 ms |
| 坐标点击 → 稳定截图 | 110.48 ms | — |
| 动画窗口强制新帧 JPEG | 33.50 ms | 31.41 ms |

## 本地 baseline / optimized A/B

仓库还提供 `MIAO_CUA_PROFILE=baseline|optimized` 的自建 A/B：

- `baseline`：每次新建 WGC 会话、默认 PNG、动作后固定等待 300 ms、无帧缓存
- `optimized`：常驻 WGC、默认 JPEG、动作后自适应稳定等待、最新帧缓存

在三组表单/列表任务、3 轮交替运行中：

- 总耗时平均从 `6352.5 ms` 降到 `2397.7 ms`（约 `2.65x`）
- 单步 p50 从 `452.3 ms` 降到 `152.1 ms`（约 `2.97x`）

复现：

```powershell
.\scripts\ab_local.ps1 -Repetitions 3
```

## 结果解读

- 这些数字只衡量本地观察与输入链路，不代表端到端任务耗时。
- 目标应用、DPI、GPU、窗口尺寸和 Windows 版本都会影响 WGC、UIA 和编码耗时。
- 对 WinForms 等 provider，UIA 往往是最慢的路径；默认截图优先策略收益最大。
- 真实动画页面可能为了等待稳定而增加 p95；可按需传入 `wait_for_stable=false` 或调整 `quiet_ms` / `timeout_ms`。
