# SBE1V1K 补丁说明与来源

基于 ImmortalWrt `master`。构建脚本 [drivers.py](../../scripts/drivers.py) 在 `defconfig` 前安装本地补丁，并核对上游已包含的网口修复。补丁不改原厂校准数据或分区。

| 组件与编号 | 用途 | 来源 |
| --- | --- | --- |
| iwinfo `998` | 按无线索引选择共享 PHY 上的接口，限制临时扫描接口的频段；直接查询候选接口以避免同名递归 | 改自 [W1700K](https://github.com/yahuisme/w1700k-immortalwrt/blob/0697c39ed4afb19ce06a20455e7e27486f253c3f/user/w1700k-patches/tree/package/network/utils/iwinfo/patches/998-fix-multi-radio-scan.patch) |
| UCI `100` | 暂存写入不完整时报错，提交失败时保留原配置，供首启脚本重试 | [W1700K](https://github.com/yahuisme/w1700k-immortalwrt/blob/46979144fffa0dd421cc8334cc2f44dc4950a9cf/user/w1700k-patches/tree/package/system/uci/patches/100-check-commit-writes.patch) |
| ath12k `950` | 按每颗芯片的有效 QMI PHY 数量限制 WMI 端点 | [Crescentm 952](https://github.com/Crescentm/sbe1v1k-firmware/blob/5d4a27b61b420969f2379a1e2ec3792fcb7875a0/patches/mac80211/952-wifi-ath12k-limit-WMI-endpoints-to-QMI-PHY-count.patch) |
| ath12k `951` | 注册无线硬件前初始化统计，避免并发查询时重复初始化 | [OpenWrt PR 27348](https://github.com/openwrt/openwrt/pull/27348) |
| ath12k `952` | 离线或漫游时按终端清队列，跳过已移除的链路 | [OpenWrt PR 27346](https://github.com/openwrt/openwrt/pull/27346) |
| ath12k `953` | 修正封装卸载下的加密 EAPOL 发送 | [Linux 1e33f8ac](https://github.com/torvalds/linux/commit/1e33f8acd837420160ea088160d8648a3db54c3b) |
| ath12k `954` | 从设备树读取各射频 MAC，补齐注销及失败时的地址表释放 | [OpenWrt PR 23786](https://github.com/openwrt/openwrt/pull/23786) · [Crescentm 960](https://github.com/Crescentm/sbe1v1k-firmware/blob/5d4a27b61b420969f2379a1e2ec3792fcb7875a0/patches/mac80211/960-wifi-ath12k-set-per-radio-MAC-address-from-DT.patch) |
| ath12k `955`–`957` | REO 刷新失败时隔离描述符，数据通路关闭时回收；队列初始化失败或删除时清理失效引用 | [OpenWrt #27415](https://github.com/openwrt/openwrt/pull/27415)，本项目适配 |
| ath12k `958` | 区分实际收到的发射功率包络与本地计算值，避免 6 GHz 接口重启后功率被误限为零 | [OpenWrt #27875](https://github.com/openwrt/openwrt/pull/27875) |
| ath12k `959` | 不支持的内存类型向固件返回零长度，避免空地址与非零长度并存 | [Linux 824978e229](https://github.com/torvalds/linux/commit/824978e229de404073e5bed742c5c5cd6f387afc) |
| ath12k `960` | AP 广播和组播正常上报发送完成状态，仅在有对应站点时附带速率 | [Linux 08b74cea6b](https://github.com/torvalds/linux/commit/08b74cea6b1234f1bd23f02424322b2c23ea2bcf)，适配 backports 7.2 |
| ath12k `961` | 重启虚拟接口时不重复计数，避免等待不存在的固件统计事件 | [Linux 07bef03ac1](https://github.com/torvalds/linux/commit/07bef03ac183424011014ae0186214326d68f415) |
| ath12k `962` | 发送失败时分别解除原始帧和扩展描述符的 DMA 映射，重试前清除旧地址 | [Linux 4de5a8a0ed](https://github.com/torvalds/linux/commit/4de5a8a0edddc453f1a4c93b6d9f09013a23b72e) |
| ath12k `963` | 停止无线固件前清除 REOQ 查找表地址，避免停机后访问寄存器 | [Linux fe2b006c15](https://github.com/torvalds/linux/commit/fe2b006c15f6b1f81524b4c1af8013bc32fa0abc) |
| ath12k `964` | 修正 HE 模式下 AP 跳过块确认（BA）窗口配置的问题 | [Linux 9b4da51a7d](https://github.com/torvalds/linux/commit/9b4da51a7d78365d920a10791ff216608239892d) |
| ath12k `965` | 按实际页数保留主机收发描述符数组，归还分配时多出的页面，不缩减队列或描述符数量 | 本项目，使用 [Linux 精确页分配接口](https://github.com/gregkh/linux/blob/v6.18.68/mm/page_alloc.c#L5593-L5617) |
| ath12k `966` | 每颗无线芯片独立缓存 RXDMA 接收缓冲区，避免长期占用与短生命周期流量共享的页面 | 参考 [VIKINGYFY 的收包内存隔离思路](https://github.com/VIKINGYFY/immortalwrt/commit/6c57d4105add93c3b983ca2dfbb4d6f66f696f92) 和 [RXDMA 独立缓存提案](https://kernelthread.org/t/cover.1791408913.git.agent00791@gmail.com)，使用独立页片段缓存而非逐包 Slab 分配 |
| ath12k `967` | 无线固件恢复时保护客户端地址表，避免查询客户端信息导致内核崩溃 | [OpenWrt PR 27975](https://github.com/openwrt/openwrt/pull/27975) |
| ath12k `968` | 无线固件在恢复中再次崩溃时，避免向尚未重建的接口设置客户端密钥 | [OpenWrt PR 28004](https://github.com/openwrt/openwrt/pull/28004) |
| [wifi-scripts](../../scripts/ath12k-recovery.patch) | 按频段生成首次无线配置；按配置节查找 PHY，仅重启匹配且启动失败的射频 | [OpenWrt #27684](https://github.com/openwrt/openwrt/pull/27684)，本项目适配 |
| EDMA `0371` | 修正 PPE 收包缓冲区的生命周期 | [OpenWrt 7b2457e9](https://github.com/openwrt/openwrt/commit/7b2457e9caeb8ec9d79c289e1fac507e88bc7076) |
| EDMA `0372` | 将 EDMA 发送完成中断分配到不同 CPU 核心 | [OpenWrt d523a7b3](https://github.com/openwrt/openwrt/commit/d523a7b32b861a76295e75938f2de95724a4433e) |
| 风扇 `0900` | SBE1V1K 风扇模式切换，保留原生温控阈值 | 本项目（Linux 6.18.67） |
| QCA8075 `0901` | 主机端完成配置后，在首个千兆 PHY 启动时额外复位一次共享的 QSGMII 收发器，避免链路已连接却不通帧 | [OpenWrt #26007 提案](https://github.com/openwrt/openwrt/commit/746738909f9a1170fa0c2a9d22e31abff44abb7e)，本项目补充复位寄存器读取错误检查 |

## 适用范围

- **无线**：基于 backports 7.2，mac80211 配方从 r24 调整为 r29。若客户端锁定了旧 BSSID，升级后请核对无线地址。
- **网口**：`0371`、`0372` 已由 ImmortalWrt 提供，只校验，不重复安装。`0901` 针对 LAN2、LAN3 共用的 QCA8075，不改变 LAN1、WAN 或 DHCP 配置。
- **风扇**：仅匹配 SBE1V1K 根节点下的风扇和原生四档表，不修改板级 DTS，也不允许通过 hwmon 直接写入 PWM。`cooling_profile` 的 `0`、`1`、`2`、`3` 依次对应自动、静音、增强、全速。静音模式仅将第二档 PWM 从 72 降至 54。

配方、前置补丁或同编号补丁不匹配时，先核对上游变更，不要强行叠加。
