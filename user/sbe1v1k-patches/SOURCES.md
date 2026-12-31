# SBE1V1K 补丁说明与来源

适用于 ImmortalWrt `master`。构建时由 [drivers.py](../../scripts/drivers.py) 在 `defconfig` 前安装本地补丁并校验上游修复。不改原厂校准数据或分区。配方或补丁不匹配时，先核对上游变更，不要强行叠加。

## 无线与配置

| 组件与编号 | 用途 | 来源 |
| --- | --- | --- |
| iwinfo `999` | 按工作频率查询驱动的信道功率上限；2.4、5、6 GHz 无线禁用且无工作频率时按配置的频段和固定信道查询，查不到时不返回 255 dBm | 本项目，沿用 iwinfo 频率列表的 nl80211 查询方式 |
| iwinfo `998` | 按无线索引匹配共享 PHY 的接口，避免同名递归；参考 [iwinfo #56](https://github.com/openwrt/iwinfo/pull/56) 在单射频 AP 写入扫描结果前过滤其他频段，运行中的 AP 直接扫描，失败时不关闭 AP 或重载 hostapd | 改自 [W1700K](https://github.com/yahuisme/w1700k-immortalwrt/blob/0697c39ed4afb19ce06a20455e7e27486f253c3f/user/w1700k-patches/tree/package/network/utils/iwinfo/patches/998-fix-multi-radio-scan.patch) |
| UCI `100` | 暂存写入不完整时报错，提交失败时保留原配置，供首启脚本重试 | [W1700K](https://github.com/yahuisme/w1700k-immortalwrt/blob/46979144fffa0dd421cc8334cc2f44dc4950a9cf/user/w1700k-patches/tree/package/system/uci/patches/100-check-commit-writes.patch) |
| [wifi-scripts](../../scripts/ath12k-recovery.patch) | 按频段生成首次无线配置；按配置节查找 PHY，仅重启匹配且启动失败的射频 | [OpenWrt PR 27684](https://github.com/openwrt/openwrt/pull/27684)，本项目适配 |
| [iwinfo.uc](../../scripts/iwinfo-scan.patch) | 按显式射频索引和频段过滤扫描缓存，保留共享接口的所有结果 | [OpenWrt PR 28029](https://github.com/openwrt/openwrt/pull/28029) |

## ath12k

基于 backports 7.2，mac80211 配方从 r24 调整为 r34。若客户端锁定了旧 BSSID，升级后请核对无线地址。

| 编号 | 用途 | 来源 |
| --- | --- | --- |
| `950` | 按每颗芯片的有效 QMI PHY 数量限制 WMI 端点 | [Crescentm 952](https://github.com/Crescentm/sbe1v1k-firmware/blob/5d4a27b61b420969f2379a1e2ec3792fcb7875a0/patches/mac80211/952-wifi-ath12k-limit-WMI-endpoints-to-QMI-PHY-count.patch) |
| `951` | 注册无线硬件前初始化统计，避免并发查询时重复初始化 | [OpenWrt PR 27348](https://github.com/openwrt/openwrt/pull/27348) |
| `952` | 离线或漫游时按终端清队列，跳过已移除的链路 | [OpenWrt PR 27346](https://github.com/openwrt/openwrt/pull/27346) |
| `953` | 修正封装卸载下的加密 EAPOL 发送 | [Linux 1e33f8ac](https://github.com/torvalds/linux/commit/1e33f8acd837420160ea088160d8648a3db54c3b) |
| `954` | 从设备树读取各射频 MAC，补齐注销及失败时的地址表释放 | [OpenWrt PR 23786](https://github.com/openwrt/openwrt/pull/23786) · [Crescentm 960](https://github.com/Crescentm/sbe1v1k-firmware/blob/5d4a27b61b420969f2379a1e2ec3792fcb7875a0/patches/mac80211/960-wifi-ath12k-set-per-radio-MAC-address-from-DT.patch) |
| `955`–`957` | REO 刷新失败时隔离描述符，数据通路关闭时回收；队列初始化失败或删除时清理失效引用 | [OpenWrt PR 27415](https://github.com/openwrt/openwrt/pull/27415)，本项目适配 |
| `958` | 区分实际收到的发射功率包络与本地计算值，避免 6 GHz 接口重启后功率被误限为零 | [OpenWrt PR 27875](https://github.com/openwrt/openwrt/pull/27875) |
| `959` | 不支持的内存类型向固件返回零长度，避免空地址与非零长度并存 | [Linux 824978e229](https://github.com/torvalds/linux/commit/824978e229de404073e5bed742c5c5cd6f387afc) |
| `960` | AP 广播和组播正常上报发送完成状态，仅在有对应站点时附带速率 | [Linux 08b74cea6b](https://github.com/torvalds/linux/commit/08b74cea6b1234f1bd23f02424322b2c23ea2bcf)，适配 backports 7.2 |
| `961` | 重启虚拟接口时不重复计数，避免等待不存在的固件统计事件 | [Linux 07bef03ac1](https://github.com/torvalds/linux/commit/07bef03ac183424011014ae0186214326d68f415) |
| `962` | 发送失败时分别解除原始帧和扩展描述符的 DMA 映射，重试前清除旧地址 | [Linux 4de5a8a0ed](https://github.com/torvalds/linux/commit/4de5a8a0edddc453f1a4c93b6d9f09013a23b72e) |
| `963` | 停止无线固件前清除 REOQ 查找表地址，避免停机后访问寄存器 | [Linux fe2b006c15](https://github.com/torvalds/linux/commit/fe2b006c15f6b1f81524b4c1af8013bc32fa0abc) |
| `964` | 修正 HE 模式下 AP 跳过块确认（BA）窗口配置的问题 | [Linux 9b4da51a7d](https://github.com/torvalds/linux/commit/9b4da51a7d78365d920a10791ff216608239892d) |
| `965` | 归还收发描述符数组多占的内存页，不缩减队列或描述符数量 | 本项目，使用 [Linux 精确页分配接口](https://github.com/gregkh/linux/blob/v6.18.68/mm/page_alloc.c#L5593-L5617) |
| `966` | 每颗芯片独立缓存 RXDMA 页片段，避免长期占用共享页面 | 参考 [VIKINGYFY 的收包内存隔离思路](https://github.com/VIKINGYFY/immortalwrt/commit/6c57d4105add93c3b983ca2dfbb4d6f66f696f92) 和 [RXDMA 独立缓存提案](https://kernelthread.org/t/cover.1791408913.git.agent00791@gmail.com)，使用独立页片段缓存而非逐包 Slab 分配 |
| `967` | 无线固件恢复时保护客户端地址表，避免查询客户端信息导致内核崩溃 | [OpenWrt PR 27975](https://github.com/openwrt/openwrt/pull/27975) |
| `968` | 无线固件在恢复中再次崩溃时，避免向尚未重建的接口设置客户端密钥 | [OpenWrt PR 28004](https://github.com/openwrt/openwrt/pull/28004) |
| `969` | 无线固件恢复后，通知 hostapd 解除普通 AP 的客户端关联，让客户端重连，避免显示已连接却无法收发数据 | [OpenWrt PR 28002](https://github.com/openwrt/openwrt/pull/28002)（`46183b07d267`），本项目适配 |
| `970` | 共享 PHY 重复应用相同规则时保留 DFS 状态和计时；仅独立的非 DFS 6 GHz 规则变化时保留 5 GHz 状态 | 本项目，修正 cfg80211 自管理监管域更新逻辑；国家、DFS 区域或 5 GHz 规则变化时仍按原流程处理 |
| `971`、`972` | 分开统计无线发送重试与最终失败，避免把未确认的 MPDU 直接计为失败 | [OpenWrt PR 27873](https://github.com/openwrt/openwrt/pull/27873)（`5fecd18503cb`），按本项目补丁顺序调整行号 |
| `973` | 将 DFS 信道可用性检查（CAC）的默认值设为 10 秒，并将更长的检查限制为 10 秒；保留原有雷达处理与命中后的禁用计时 | 本项目，在 cfg80211 应用监管规则时限制实际检查时长，保留原始规则 |

`969` 依赖默认开启的 `disassoc_low_ack=1`，跳过没有接口引用的站点、Mesh 和 P2P GO。共享 PHY 每个客户端只上报一次，不按链路重复上报。MLO 和 6 GHz 重连效果尚未实机验证。

## 网口与风扇

ImmortalWrt 已包含 EDMA `0371`、`0372`，只校验，不重复安装。`0901` 仅针对 LAN2、LAN3 共用的 QCA8075，不改变 LAN1、WAN 或 DHCP 配置。

| 组件与编号 | 用途 | 来源 |
| --- | --- | --- |
| EDMA `0371` | 修正 PPE 收包缓冲区的生命周期 | [OpenWrt 7b2457e9](https://github.com/openwrt/openwrt/commit/7b2457e9caeb8ec9d79c289e1fac507e88bc7076) |
| EDMA `0372` | 将 EDMA 发送完成中断分配到不同 CPU 核心 | [OpenWrt d523a7b3](https://github.com/openwrt/openwrt/commit/d523a7b32b861a76295e75938f2de95724a4433e) |
| PPE `0902`、`0903` | 避免重复停用 NAPI；网口初始化失败时按顺序释放已创建的端口和时钟 | [OpenWrt PR 25569](https://github.com/openwrt/openwrt/pull/25569)（`c897c0c201` 的 `0363`、`0364`，不重复引入收包修复） |
| EDMA `0904` | 修正发送队列停止与唤醒的竞态，区分描述符不足和 DMA 映射失败 | [OpenWrt PR 27227](https://github.com/openwrt/openwrt/pull/27227)（`23cf1268cd`，原编号 `0371`，不同于上面的收包修复） |
| QCA8075 `0901` | 主机配置后，在首个千兆 PHY 启动时复位共享 QSGMII 收发器，避免连通却不转发 | [OpenWrt PR 26007 提案](https://github.com/openwrt/openwrt/commit/746738909f9a1170fa0c2a9d22e31abff44abb7e)，本项目补充复位寄存器读取错误检查 |
| 风扇 `0900` | SBE1V1K 16 档风扇模式切换 | 本项目（Linux 6.18.68） |

[板级补丁](../../scripts/sbe1v1k-fan.patch)为 `top-glue-thermal` 配置 16 档温控，保留 65°C 和 80°C 的输出及过热保护。`0900` 仅在本机根节点风扇的 16 档表完全匹配时启用模式切换，禁止通过 hwmon 直接写 PWM。`cooling_profile` 的 `0`、`1`、`2`、`3` 依次对应自动、静音、增强、全速，独立于内核请求的 0–15 档。LuCI 从 1 开始显示，范围为 `1/16` 至 `16/16`。详见[风扇控制](https://github.com/yahuisme/packages/tree/main/luci-app-sbe1v1k-fancontrol)。
