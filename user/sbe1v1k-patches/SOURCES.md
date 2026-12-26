# SBE1V1K 补丁说明与来源

基于 ImmortalWrt `master`。构建脚本 [drivers.py](../../scripts/drivers.py) 在 `defconfig` 前安装本地补丁，并核对上游已包含的网口修复。补丁不改原厂校准数据或分区。

| 组件与编号 | 用途 | 来源 |
| --- | --- | --- |
| UCI `100` | 暂存写入不完整时报错，提交失败时保留原配置，供首启脚本重试 | [W1700K](https://github.com/yahuisme/w1700k-immortalwrt/blob/46979144fffa0dd421cc8334cc2f44dc4950a9cf/user/w1700k-patches/tree/package/system/uci/patches/100-check-commit-writes.patch) |
| ath12k `950` | 按每颗芯片的有效 QMI PHY 数量限制 WMI 端点 | [Crescentm 952](https://github.com/Crescentm/sbe1v1k-firmware/blob/5d4a27b61b420969f2379a1e2ec3792fcb7875a0/patches/mac80211/952-wifi-ath12k-limit-WMI-endpoints-to-QMI-PHY-count.patch) |
| ath12k `951` | 注册无线硬件前初始化统计，避免并发查询时重复初始化 | [OpenWrt PR 27348](https://github.com/openwrt/openwrt/pull/27348) |
| ath12k `952` | 离线或漫游时按终端清队列，跳过已移除的链路 | [OpenWrt PR 27346](https://github.com/openwrt/openwrt/pull/27346) |
| ath12k `953` | 修正封装卸载下的加密 EAPOL 发送 | [Linux 1e33f8ac](https://github.com/torvalds/linux/commit/1e33f8acd837420160ea088160d8648a3db54c3b) |
| ath12k `954` | 从设备树读取各射频 MAC，补齐注销及失败时的地址表释放 | [OpenWrt PR 23786](https://github.com/openwrt/openwrt/pull/23786) · [Crescentm 960](https://github.com/Crescentm/sbe1v1k-firmware/blob/5d4a27b61b420969f2379a1e2ec3792fcb7875a0/patches/mac80211/960-wifi-ath12k-set-per-radio-MAC-address-from-DT.patch) |
| ath12k `955`–`957` | REO 刷新失败时隔离描述符，数据通路关闭时回收；队列初始化失败或删除时清理失效引用 | [OpenWrt #27415](https://github.com/openwrt/openwrt/pull/27415)，本项目适配 |
| ath12k `958` | 区分实际收到的发射功率包络与本地计算值，避免 6 GHz 接口重启后功率被误限为零 | [OpenWrt #27875](https://github.com/openwrt/openwrt/pull/27875) |
| [wifi-scripts](../../scripts/ath12k-recovery.patch) | 按频段生成首次无线配置；按配置节查找 PHY，仅重启匹配且启动失败的射频 | [OpenWrt #27684](https://github.com/openwrt/openwrt/pull/27684)，本项目适配 |
| EDMA `0371` | 修正 PPE 收包缓冲区的生命周期 | [OpenWrt 7b2457e9](https://github.com/openwrt/openwrt/commit/7b2457e9caeb8ec9d79c289e1fac507e88bc7076) |
| EDMA `0372` | 将 EDMA 发送完成中断分配到不同 CPU 核心 | [OpenWrt d523a7b3](https://github.com/openwrt/openwrt/commit/d523a7b32b861a76295e75938f2de95724a4433e) |
| 风扇 `0900` | SBE1V1K 风扇模式切换，保留原生温控阈值 | 本项目（Linux 6.18.67） |

## 适用范围

- **无线**：基于 backports 7.2，mac80211 配方从 r24 调整为 r26。若客户端锁定了旧 BSSID，升级后请核对无线地址。
- **网口**：`0371`、`0372` 已由 ImmortalWrt 提供，只校验，不重复安装。
- **风扇**：仅匹配 SBE1V1K 根节点下的风扇和原生四档表，不修改板级 DTS，也不允许通过 hwmon 直接写入 PWM。`cooling_profile` 的 `0`、`1`、`2`、`3` 依次对应自动、静音、增强、全速。静音模式仅将第二档 PWM 从 72 降至 54。

配方、前置补丁或同编号补丁不匹配时，先核对上游变更，不要强行叠加。
