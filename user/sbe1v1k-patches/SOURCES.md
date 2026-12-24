# SBE1V1K 固件补丁

基于 ImmortalWrt `master`，由 [drivers.py](../../scripts/drivers.py) 在 `defconfig` 前安装，随固件编译。保留各补丁署名，不改原厂校准数据或分区。

| 编号 | 用途 | 来源 |
| --- | --- | --- |
| UCI 100 | 暂存写入不完整时报错，提交失败时保留原配置，供首启脚本重试 | [W1700K](https://github.com/yahuisme/w1700k-immortalwrt/blob/46979144fffa0dd421cc8334cc2f44dc4950a9cf/user/w1700k-patches/tree/package/system/uci/patches/100-check-commit-writes.patch) |
| 950 | 按每颗芯片的有效 QMI PHY 数量限制 WMI 端点 | [Crescentm 952](https://github.com/Crescentm/sbe1v1k-firmware/blob/5d4a27b61b420969f2379a1e2ec3792fcb7875a0/patches/mac80211/952-wifi-ath12k-limit-WMI-endpoints-to-QMI-PHY-count.patch) |
| 951 | 注册无线硬件前初始化统计，避免并发查询时重复初始化 | [OpenWrt PR 27348](https://github.com/openwrt/openwrt/pull/27348) |
| 952 | 离线或漫游时按终端清队列，跳过已移除的链路 | [OpenWrt PR 27346](https://github.com/openwrt/openwrt/pull/27346) |
| 953 | 修正封装卸载下的加密 EAPOL 发送 | [Linux 1e33f8ac](https://github.com/torvalds/linux/commit/1e33f8acd837420160ea088160d8648a3db54c3b) |
| 954 | 从设备树读取各射频 MAC，补齐注销及失败时的地址表释放 | [OpenWrt PR 23786](https://github.com/openwrt/openwrt/pull/23786) · [Crescentm 960](https://github.com/Crescentm/sbe1v1k-firmware/blob/5d4a27b61b420969f2379a1e2ec3792fcb7875a0/patches/mac80211/960-wifi-ath12k-set-per-radio-MAC-address-from-DT.patch) |
| 0371 | 修正 PPE 收包缓冲区的生命周期 | [OpenWrt 7b2457e9](https://github.com/openwrt/openwrt/commit/7b2457e9caeb8ec9d79c289e1fac507e88bc7076) |
| 0372 | 将 EDMA 发送完成中断分配到不同 CPU 核心 | [OpenWrt d523a7b3](https://github.com/openwrt/openwrt/commit/d523a7b32b861a76295e75938f2de95724a4433e) |
| 0900 | SBE1V1K 风扇模式切换，保留原生温控阈值 | 本项目（Linux 6.18.67） |

风扇补丁仅匹配 Askey SBE1V1K 根风扇节点及原生四档表。`cooling_profile` 接受 0/1/2/3，分别对应自动/静音/增强/全速；静音仅将第二档 PWM 由 72 调至 54；拒绝该设备的直接 hwmon PWM 写入。板级 DTS 不变。

无线补丁基于 backports 7.2，配方从 r24 调整为 r25。网口补丁 `0371`、`0372` 已由 ImmortalWrt 提供，本项目仅校验，不再重复安装。配方、前置补丁或同编号内容冲突时需重新核对，不能强行叠加。升级后，如终端按旧 BSSID 锁定了接入点，请重新核对无线地址。
