// SPDX-License-Identifier: GPL-2.0+
/*
 * SBE1V1K eMMC recovery: single-partition backup, verified sysupgrade
 * streaming and assistant-directed boot installation.
 */

#include <dm.h>
#include <dm/ofnode.h>
#include <blk.h>
#include <env.h>
#include <image.h>
#include <log.h>
#include <lmb.h>
#include <mapmem.h>
#include <malloc.h>
#include <memalign.h>
#include <command.h>
#include <mmc.h>
#include <net-lwip.h>
#include <net.h>
#include <part.h>
#include <pwm.h>
#include <initcall.h>
#include <watchdog.h>
#include <linux/delay.h>
#include <linux/errno.h>
#include <linux/string.h>
#include <linux/libfdt.h>
#include <console.h>
#include <asm/global_data.h>
#include <dm/pinctrl.h>
#include <dm/uclass.h>
#include <button.h>

#ifdef crc32
#undef crc32
#endif
#include <u-boot/crc.h>
#include <u-boot/sha256.h>
#include <u-boot/uuid.h>

#include <lwip/netif.h>
#include <lwip/pbuf.h>
#include <lwip/ip.h>
#include <lwip/timeouts.h>
#include <lwip/udp.h>
#include <lwip/apps/httpd.h>
#include <lwip/apps/fs.h>
#include <lwip/prot/dhcp.h>
#include <lwip/prot/iana.h>
#include <version.h>
#include <timestamp.h>
#include <limits.h>
#include <vsprintf.h>
#include <miiphy.h>
#include <linux/mii.h>
#include <timer.h>
#include <asm/io.h>
#include <asm/unaligned.h>
#include <stdarg.h>

DECLARE_GLOBAL_DATA_PTR;

__weak void recovery_board_watchdog_kick(void)
{
}

__weak void recovery_board_http_acl(bool enable)
{
}

static void recovery_watchdog_poll(void)
{
	recovery_board_watchdog_kick();
	WATCHDOG_RESET();
}

static bool recovery_debug_enabled(void)
{
	return env_get_yesno("recovery_debug") == 1;
}

static void __printf(1, 2) recovery_debug_printf(const char *fmt, ...)
{
	va_list ap;

	if (!recovery_debug_enabled())
		return;

	va_start(ap, fmt);
	vprintf(fmt, ap);
	va_end(ap);
}

static bool recovery_board_is_sbe1v1k(void)
{
	return ofnode_device_is_compatible(ofnode_root(), "askey,sbe1v1k");
}

#define RECOVERY_MAX_UBOOT_SIZE_MMC (4 * 1024 * 1024UL)
#define RECOVERY_MMC_WRITE_CHUNK    (1024 * 1024UL)
#define RECOVERY_MMC_BACKUP_CHUNK   (16 * 1024 * 1024UL)
#define RECOVERY_MMC_ERASE_CHUNK    (32 * 1024 * 1024ULL)
#define RECOVERY_MMC_ERASE_PROGRESS_STEPS 1000U
#define RECOVERY_SQUASHFS_MAGIC      0x73717368U
#define RECOVERY_SQUASHFS_MAJOR      4U
#define RECOVERY_SQUASHFS_MAJOR_OFF  28U
#define RECOVERY_SQUASHFS_BYTES_OFF  40U
#define RECOVERY_SQUASHFS_HEADER_MIN 96U
#define RECOVERY_SBE1V1K_CHAINLOADER_START 110626ULL
#define RECOVERY_SBE1V1K_CHAINLOADER_SIZE  8192ULL
#define RECOVERY_SBE1V1K_KERNEL_START      118818ULL
#define RECOVERY_SBE1V1K_KERNEL_SIZE       65536ULL
#define RECOVERY_SBE1V1K_ROOTFS_START      184354ULL
#define RECOVERY_SBE1V1K_ROOTFS_SIZE       2097152ULL
#define RECOVERY_SBE1V1K_DATA_START        2281506ULL
#define RECOVERY_SBE1V1K_MAINLINE_KERNEL_START 81954ULL
#define RECOVERY_SBE1V1K_MAINLINE_KERNEL_SIZE  14336ULL
#define RECOVERY_SBE1V1K_MAINLINE_ROOTFS_START 110626ULL
#define RECOVERY_SBE1V1K_MAINLINE_ROOTFS_SIZE  249856ULL
#define RECOVERY_SBE1V1K_MAINLINE_DATA_START   610338ULL
#define RECOVERY_SBE1V1K_MAINLINE_DATA_SIZE    1048576ULL
#define RECOVERY_SBE1V1K_ARCHIVE "stock_hlos"
#define RECOVERY_SBE1V1K_EXPANDED_ROOTFS_SIZE  1048576ULL
#define RECOVERY_SBE1V1K_EXPANDED_KERNEL_START 1159202ULL
#define RECOVERY_SBE1V1K_EXPANDED_KERNEL_SIZE  65536ULL
#define RECOVERY_SBE1V1K_EXPANDED_DATA_START   1224738ULL
#define RECOVERY_SBE1V1K_EXPANDED_DATA_SIZE    2097152ULL
#define RECOVERY_SBE1V1K_MAINLINE_UBOOT_START  5201954ULL
#define RECOVERY_SBE1V1K_MAINLINE_UBOOT_SIZE   65536ULL
#define RECOVERY_SBE1V1K_HLOS_START            81954ULL
#define RECOVERY_SBE1V1K_HLOS_SIZE             14336ULL
#define RECOVERY_SBE1V1K_HLOS_1_START          96290ULL
#define RECOVERY_SBE1V1K_HLOS_1_SIZE           14336ULL
#define RECOVERY_SBE1V1K_FIT_TFTP_ADDR         0x80000000UL
#define RECOVERY_GPT_TYPE_BASIC_DATA       "EBD0A0A2-B9E5-4433-87C0-68B6B72699C7"
#define RECOVERY_GPT_TYPE_LINUX_FS         "0FC63DAF-8483-4772-8E79-3D69D8477DE4"

/* Delay before reboot after flashing completes, to let browser finish reads */
#define REBOOT_DELAY_MS        3000
#define FLASH_START_DELAY_MS   3000
#define RECOVERY_STATIC_IPADDR           "172.16.252.1"
#define RECOVERY_STATIC_NETMASK          "255.255.0.0"
#define RECOVERY_STATIC_GATEWAY          "0.0.0.0"
#define RECOVERY_DHCP_CLIENT_IPADDR      "172.16.252.252"
#define RECOVERY_DHCP_BROADCAST_IPADDR   "172.16.255.255"
#define RECOVERY_DHCP_LEASE_SECS         86400U
#define RECOVERY_DHCP_MAX_MSG_LEN        1500
#define RECOVERY_LED_PORTS     2
#define RECOVERY_LED_POLL_MS   100
#define RECOVERY_STATUS_LED_MAX           8
#define RECOVERY_STATUS_PWM_PERIOD_NS     1000000U
#define RECOVERY_STATUS_HW_PWM_UPDATE_MS  20
#define RECOVERY_STATUS_BREATHE_PERIOD_MS 3200
#define RECOVERY_STATUS_BREATHE_HALF_MS   (RECOVERY_STATUS_BREATHE_PERIOD_MS / 2)
#define RECOVERY_STATUS_SWEEP_STEP_MS     1400
#define RECOVERY_STATUS_OVERLAP_FP        (2 * 256)
#define RECOVERY_STATUS_BRIGHTNESS_FP     256
#define RECOVERY_STATUS_BREATHE_MIN_FP    64
#define RECOVERY_STATUS_PWM_NODE          "/recovery-status-pwm-leds"
#define RECOVERY_PWM_POLARITY_INVERTED    BIT(0)

#define RECOVERY_GPIO_SYSCTL_BASE      0x1fbf0200
#define RECOVERY_CHIP_SCU_BASE         0x1fa20000
#define RECOVERY_REG_GPIO_DATA         0x0004
#define RECOVERY_REG_GPIO_OE           0x0014
#define RECOVERY_REG_GPIO_CTRL         0x0000
#define RECOVERY_REG_GPIO_CTRL1        0x0020
#define RECOVERY_REG_GPIO_FLASH_MODE_CFG 0x0034
#define RECOVERY_REG_GPIO_CTRL2        0x0060
#define RECOVERY_REG_GPIO_CTRL3        0x0064
#define RECOVERY_REG_GPIO_DATA1        0x0070
#define RECOVERY_REG_GPIO_OE1          0x0078
#define RECOVERY_REG_GPIO_2ND_I2C_MODE 0x0214
#define RECOVERY_REG_GPIO_FLASH_MODE_CFG_EXT 0x0068

#define RECOVERY_GPIO_LAN0_LED0_MODE_MASK BIT(3)
#define RECOVERY_GPIO_LAN0_LED1_MODE_MASK BIT(4)
#define RECOVERY_GPIO_LAN1_LED0_MODE_MASK BIT(5)
#define RECOVERY_GPIO_LAN1_LED1_MODE_MASK BIT(6)
#define RECOVERY_APPSBLENV_PART "0#0:APPSBLENV"
#define RECOVERY_APPSBLENV_SIZE (256 * 1024UL)
#define RECOVERY_ENV_CRC_SIZE   4
#define RECOVERY_SBE1V1K_REPARTITION_TOKEN "SBE1V1K_REPARTITION:"
#define RECOVERY_INSTALL_LEN (sizeof(RECOVERY_SBE1V1K_REPARTITION_TOKEN) - 1 + SHA256_SUM_LEN * 2)
#define RECOVERY_SBE1V1K_CHAINLOADER_PART "0#chainloader"
#define RECOVERY_SBE1V1K_HLOS_1_TYPE_GUID "A71DA577-7F81-4626-B4A2-E377F9174525"
#define RECOVERY_SBE1V1K_LAYOUT_ENV "sbe1v1k_partition_profile"
#define RECOVERY_QWRT_BUTTON_PRESSES 5U
#define RECOVERY_QWRT_BUTTON_WINDOW_MS 10000UL
#define RECOVERY_PARTITIONS_JSON_MAX (32 * 1024UL)
#define RECOVERY_BACKUP_MAGIC         0x52424b50U
#define RECOVERY_BACKUP_NAME_MAX      100U
#define RECOVERY_TAR_CHKSUM_OFF        148U
#define RECOVERY_TAR_CHKSUM_LEN        8U
#define RECOVERY_PREPARE_START_DELAY_MS 100U
#define RECOVERY_PREPARE_TIMEOUT_MS 120000U

struct recovery_backup_source {
	int hwpart;
	int number;
	lbaint_t start;
	lbaint_t blocks;
	ulong blksz;
	unsigned long long bytes;
	char name[PART_NAME_LEN + 1];
	char filename[RECOVERY_BACKUP_NAME_MAX];
};

struct recovery_backup_file {
	u32 magic;
	struct blk_desc *desc;
	struct recovery_backup_source source;
	lbaint_t next_lba;
	lbaint_t blocks_left;
	ulong blksz;
	u8 *cache;
	size_t cache_capacity;
	size_t cache_len;
	size_t cache_off;
	char http_header[320];
	size_t http_header_len;
	size_t http_header_off;
	bool active_counted;
	bool user_restored;
};

/* Small controls and the bounded in-memory update never share a payload. */
static u8 recv_base[RECOVERY_INSTALL_LEN + 1];
static u32 recv_off;
static u32 recv_total;
static int post_ok;
static int upload_done;
static void *post_connection;
static struct recovery_status_led_ctrl *recovery_runtime_status_leds;
static int flash_request;
static int prepare_request;
static volatile int reboot_request;
static unsigned int recovery_backup_active;
/* Progress for /status polling */
static volatile u32 prog_total; /* combined total for backward compat */
static volatile u32 prog_done;  /* combined done for backward compat */
static volatile u32 prog_erase_total;
static volatile u32 prog_erase_done;
static volatile u32 prog_write_total;
static volatile u32 prog_write_done;
/* Phase 4: ready for upload. Phase 5: validated, waiting for installation. */
static volatile int prog_phase; /* -2 refused before write, -1 error, 0 idle, 1 erase, 2 write, 3 done */
static volatile int prog_reboot;
/* Never clear this between GPT/boot installation and the final firmware commit. */
static bool storage_touched;

static void recovery_fail(void)
{
	post_ok = 0;
	prog_phase = storage_touched ? -1 : -2;
}

static void post_delay_cb(void *arg)
{
    (void)arg;
    flash_request = 1;
}

static void prepare_delay_cb(void *arg)
{
	(void)arg;
	prepare_request = 1;
}

static void reboot_delay_cb(void *arg)
{
    (void)arg;
    reboot_request = 1;
}

static void recovery_prepare_static_network(void)
{
	env_set("ipaddr", RECOVERY_STATIC_IPADDR);
	env_set("netmask", RECOVERY_STATIC_NETMASK);
	env_set("gatewayip", RECOVERY_STATIC_GATEWAY);
}

enum recovery_sbe1v1k_layout {
	RECOVERY_SBE1V1K_LAYOUT_UNKNOWN = 0,
	RECOVERY_SBE1V1K_LAYOUT_MAINLINE,
	RECOVERY_SBE1V1K_LAYOUT_QWRT,
	RECOVERY_SBE1V1K_LAYOUT_LARGE,
	RECOVERY_SBE1V1K_LAYOUT_EXPANDED,
	RECOVERY_SBE1V1K_LAYOUT_FACTORY, /* migration source only */
};

struct recovery_sbe1v1k_layout_desc {
	enum recovery_sbe1v1k_layout id;
	const char *kernel_part;
	const char *rootfs_part;
	const char *data_part;
	const char *uboot_part;
	const char *kernpart;
	const char *rootarg;
	lbaint_t kernel_start;
	lbaint_t kernel_size;
	lbaint_t rootfs_start;
	lbaint_t rootfs_size;
	lbaint_t data_start;
	lbaint_t data_size;
	lbaint_t uboot_start;
	lbaint_t uboot_size;
	size_t kernel_pad;
};

/* Same upstream PARTLABELs and loader, distinct physical kernel slots. */
#define SBE1V1K_HLOS_FIELDS \
	.kernel_part = "0#0:HLOS", \
	.rootfs_part = "0#rootfs", \
	.data_part = "0#rootfs_data", \
	.uboot_part = "0#rsvd_2", \
	.kernpart = "0:HLOS", \
	.rootarg = "/dev/mmcblk0p27", \
	.rootfs_start = RECOVERY_SBE1V1K_MAINLINE_ROOTFS_START, \
	.uboot_start = RECOVERY_SBE1V1K_MAINLINE_UBOOT_START, \
	.uboot_size = RECOVERY_SBE1V1K_MAINLINE_UBOOT_SIZE,

static const struct recovery_sbe1v1k_layout_desc sbe1v1k_layout_mainline = {
	.id = RECOVERY_SBE1V1K_LAYOUT_MAINLINE,
	SBE1V1K_HLOS_FIELDS
	.kernel_start = RECOVERY_SBE1V1K_MAINLINE_KERNEL_START,
	.kernel_size = RECOVERY_SBE1V1K_MAINLINE_KERNEL_SIZE,
	.rootfs_size = RECOVERY_SBE1V1K_MAINLINE_ROOTFS_SIZE,
	.data_start = RECOVERY_SBE1V1K_MAINLINE_DATA_START,
	.data_size = RECOVERY_SBE1V1K_MAINLINE_DATA_SIZE,
	.kernel_pad = RECOVERY_SBE1V1K_MAINLINE_KERNEL_SIZE * 512,
};

static const struct recovery_sbe1v1k_layout_desc sbe1v1k_layout_expanded = {
	.id = RECOVERY_SBE1V1K_LAYOUT_EXPANDED,
	SBE1V1K_HLOS_FIELDS
	.kernel_start = RECOVERY_SBE1V1K_EXPANDED_KERNEL_START,
	.kernel_size = RECOVERY_SBE1V1K_EXPANDED_KERNEL_SIZE,
	.rootfs_size = RECOVERY_SBE1V1K_EXPANDED_ROOTFS_SIZE,
	.data_start = RECOVERY_SBE1V1K_EXPANDED_DATA_START,
	.data_size = RECOVERY_SBE1V1K_EXPANDED_DATA_SIZE,
	.kernel_pad = RECOVERY_SBE1V1K_EXPANDED_KERNEL_SIZE * 512,
};
#undef SBE1V1K_HLOS_FIELDS

static const struct recovery_sbe1v1k_layout_desc sbe1v1k_layout_large = {
	.id = RECOVERY_SBE1V1K_LAYOUT_LARGE,
	.kernel_part = "0#kernel",
	.rootfs_part = "0#rootfs",
	.data_part = "0#rootfs_data",
	.uboot_part = RECOVERY_SBE1V1K_CHAINLOADER_PART,
	.kernpart = "kernel",
	.rootarg = "PARTLABEL=rootfs",
	.kernel_start = RECOVERY_SBE1V1K_KERNEL_START,
	.kernel_size = RECOVERY_SBE1V1K_KERNEL_SIZE,
	.rootfs_start = RECOVERY_SBE1V1K_ROOTFS_START,
	.rootfs_size = RECOVERY_SBE1V1K_ROOTFS_SIZE,
	.data_start = RECOVERY_SBE1V1K_DATA_START,
	.data_size = 0,
	.uboot_start = RECOVERY_SBE1V1K_CHAINLOADER_START,
	.uboot_size = RECOVERY_SBE1V1K_CHAINLOADER_SIZE,
	.kernel_pad = RECOVERY_SBE1V1K_KERNEL_SIZE * 512,
};

static bool current_prepare_only;
static size_t prepare_size;
static u8 *post_dest;
static enum recovery_sbe1v1k_layout active_sbe1v1k_layout =
	RECOVERY_SBE1V1K_LAYOUT_UNKNOWN;
/* Bind the source-only exception to one verified primary GPT. */
static u8 factory_digest[SHA256_SUM_LEN];
static bool factory_gap, factory_compact;

/* QWRT is an explicit, session-only capability. */
static bool qwrt_button_unlocked;
static unsigned int qwrt_button_presses;
static ulong qwrt_press_times[RECOVERY_QWRT_BUTTON_PRESSES];
static enum button_state_t qwrt_button_last_state;
static struct udevice *qwrt_button;
static bool qwrt_button_available;

static const char *install_block = "";
static bool recovery_boot_ready(void);
static bool boot_ready;
static char boot_sha256[SHA256_SUM_LEN * 2 + 1];
static bool web_update_ready;
static u8 *update_fit;
static char update_sha256[sizeof(boot_sha256)];
static char update_id[17];

struct recovery_led_ctrl {
	struct udevice *mdio_dev;
	ulong last_poll;
};

struct recovery_status_pwm_led {
	struct udevice *pwm;
	uint channel;
	uint period_ns;
	bool active_low;
	bool valid;
};

struct recovery_status_led_ctrl {
	struct recovery_status_pwm_led pwm_leds[RECOVERY_STATUS_LED_MAX];
	int pwm_count;
	bool use_pwm;
	ulong start_ms;
	ulong last_pwm_update;
};

struct recovery_dhcp_server {
	struct udp_pcb *pcb;
	struct netif *netif;
	ip4_addr_t server_ip;
	ip4_addr_t client_ip;
	ip4_addr_t netmask;
	ip4_addr_t router;
	ip4_addr_t broadcast;
	ip4_addr_t dns;
};

static const int recovery_led_phy_addrs[RECOVERY_LED_PORTS] = { 9, 10 };
static const u8 recovery_green_led_gpios[RECOVERY_LED_PORTS] = { 43, 44 };
static const u8 recovery_yellow_led_gpios[RECOVERY_LED_PORTS] = { 33, 34 };

static void recovery_led_ctrl_free(struct recovery_led_ctrl *ctrl)
{
	memset(ctrl, 0, sizeof(*ctrl));
}

static bool recovery_gpio_flash_mode_bit(u8 gpio, uintptr_t *reg, u32 *mask)
{
	if (gpio <= 15) {
		*reg = RECOVERY_GPIO_SYSCTL_BASE + RECOVERY_REG_GPIO_FLASH_MODE_CFG;
		*mask = BIT(gpio);
		return true;
	}

	if (gpio >= 16 && gpio <= 31) {
		*reg = RECOVERY_GPIO_SYSCTL_BASE + RECOVERY_REG_GPIO_FLASH_MODE_CFG_EXT;
		*mask = BIT(gpio - 16);
		return true;
	}

	if (gpio >= 36 && gpio <= 51) {
		*reg = RECOVERY_GPIO_SYSCTL_BASE + RECOVERY_REG_GPIO_FLASH_MODE_CFG_EXT;
		*mask = BIT(gpio - 20);
		return true;
	}

	return false;
}

static void recovery_clrsetbits_le32(uintptr_t addr, u32 clear, u32 set)
{
	u32 val = readl((void __iomem *)addr);

	val &= ~clear;
	val |= set;
	writel(val, (void __iomem *)addr);
}

static uintptr_t recovery_gpio_data_reg(u8 gpio)
{
	return RECOVERY_GPIO_SYSCTL_BASE +
	       (gpio < 32 ? RECOVERY_REG_GPIO_DATA : RECOVERY_REG_GPIO_DATA1);
}

static uintptr_t recovery_gpio_oe_reg(u8 gpio)
{
	return RECOVERY_GPIO_SYSCTL_BASE +
	       (gpio < 32 ? RECOVERY_REG_GPIO_OE : RECOVERY_REG_GPIO_OE1);
}

static uintptr_t recovery_gpio_dir_reg(u8 gpio)
{
	static const u16 dir_regs[] = {
		RECOVERY_REG_GPIO_CTRL,
		RECOVERY_REG_GPIO_CTRL1,
		RECOVERY_REG_GPIO_CTRL2,
		RECOVERY_REG_GPIO_CTRL3,
	};

	return RECOVERY_GPIO_SYSCTL_BASE + dir_regs[gpio / 16];
}

static void recovery_gpio_direction_output(u8 gpio)
{
	u32 bank_bit = BIT(gpio % 32);
	u32 dir_bit = BIT(2 * (gpio % 16));

	recovery_clrsetbits_le32(recovery_gpio_oe_reg(gpio), 0, bank_bit);
	recovery_clrsetbits_le32(recovery_gpio_dir_reg(gpio), 0, dir_bit);
}

static void recovery_gpio_prepare_output(u8 gpio)
{
	uintptr_t reg;
	u32 mask;

	if (recovery_gpio_flash_mode_bit(gpio, &reg, &mask))
		recovery_clrsetbits_le32(reg, mask, 0);

	recovery_gpio_direction_output(gpio);
}

static void recovery_gpio_set_value(u8 gpio, bool active_low, int active)
{
	u32 bit = BIT(gpio % 32);
	uintptr_t reg = recovery_gpio_data_reg(gpio);
	u32 set = active_low ? (active ? 0 : bit) : (active ? bit : 0);

	recovery_clrsetbits_le32(reg, bit, set);
}

static void recovery_led_set_pin(u8 gpio, int on)
{
	recovery_gpio_set_value(gpio, true, on);
}

#if CONFIG_IS_ENABLED(DM_PWM)
static void recovery_status_pwm_shutdown(struct recovery_status_led_ctrl *ctrl)
{
	int i;

	if (!ctrl->pwm_count)
		return;

	for (i = 0; i < ctrl->pwm_count; i++) {
		struct recovery_status_pwm_led *led = &ctrl->pwm_leds[i];

		if (!led->valid)
			continue;

		pwm_set_config(led->pwm, led->channel, led->period_ns, 0);
		pwm_set_enable(led->pwm, led->channel, true);
	}

	ctrl->use_pwm = false;
}

static int recovery_status_pwm_select_state(struct recovery_status_led_ctrl *ctrl)
{
	int i, j, ret;

	for (i = 0; i < ctrl->pwm_count; i++) {
		struct udevice *pwm = ctrl->pwm_leds[i].pwm;
		bool seen = false;

		for (j = 0; j < i; j++) {
			if (ctrl->pwm_leds[j].pwm == pwm) {
				seen = true;
				break;
			}
		}
		if (seen)
			continue;

		ret = pinctrl_select_state(pwm, "recovery");
		if (ret)
			return ret;
	}

	return 0;
}

static int recovery_status_pwm_parse_led(ofnode node,
					 struct recovery_status_pwm_led *led)
{
	struct ofnode_phandle_args args;
	struct udevice *pwm;
	int ret;

	memset(led, 0, sizeof(*led));

	ret = ofnode_parse_phandle_with_args(node, "pwms", "#pwm-cells", 0, 0,
					     &args);
	if (ret)
		return ret;
	if (args.args_count < 2)
		return -EINVAL;

	ret = uclass_get_device_by_ofnode(UCLASS_PWM, args.node, &pwm);
	if (ret)
		return ret;

	led->pwm = pwm;
	led->channel = args.args[0];
	led->period_ns = args.args[1] ? args.args[1] :
			 RECOVERY_STATUS_PWM_PERIOD_NS;
	led->active_low = args.args_count > 2 &&
			  (args.args[2] & RECOVERY_PWM_POLARITY_INVERTED);
	led->valid = true;

	return 0;
}

static int recovery_status_pwm_init(struct recovery_status_led_ctrl *ctrl)
{
	ofnode pwm_leds, node;
	int i, ret;

	pwm_leds = ofnode_path(RECOVERY_STATUS_PWM_NODE);
	if (!ofnode_valid(pwm_leds))
		return -ENOENT;

	ctrl->pwm_count = 0;
	ofnode_for_each_subnode(node, pwm_leds) {
		if (ctrl->pwm_count >= ARRAY_SIZE(ctrl->pwm_leds))
			break;

		ret = recovery_status_pwm_parse_led(node,
						    &ctrl->pwm_leds[ctrl->pwm_count]);
		if (ret) {
			printf("Recovery PWM LED %s parse failed: %d\n",
			       ofnode_get_name(node), ret);
			goto err;
		}

		ctrl->pwm_count++;
	}

	if (!ctrl->pwm_count)
		return -ENOENT;

	for (i = 0; i < ctrl->pwm_count; i++) {
		struct recovery_status_pwm_led *led = &ctrl->pwm_leds[i];

		ret = pwm_set_invert(led->pwm, led->channel, led->active_low);
		if (ret)
			goto err;

		ret = pwm_set_config(led->pwm, led->channel, led->period_ns, 0);
		if (ret)
			goto err;
	}

	ret = recovery_status_pwm_select_state(ctrl);
	if (ret)
		goto err;

	for (i = 0; i < ctrl->pwm_count; i++) {
		struct recovery_status_pwm_led *led = &ctrl->pwm_leds[i];

		ret = pwm_set_enable(led->pwm, led->channel, true);
		if (ret)
			goto err;
	}

	ctrl->use_pwm = true;
	ctrl->last_pwm_update = 0;

	if (recovery_debug_enabled()) {
		printf("Recovery status LEDs using hardware PWM:");
		for (i = 0; i < ctrl->pwm_count; i++)
			printf(" ch%u/%uns%s", ctrl->pwm_leds[i].channel,
			       ctrl->pwm_leds[i].period_ns,
			       ctrl->pwm_leds[i].active_low ? "(L)" : "");
		printf("\n");
	}

	return 0;

err:
	recovery_status_pwm_shutdown(ctrl);
	memset(ctrl->pwm_leds, 0, sizeof(ctrl->pwm_leds));
	ctrl->pwm_count = 0;
	ctrl->use_pwm = false;

	return ret;
}
#else
static void recovery_status_pwm_shutdown(struct recovery_status_led_ctrl *ctrl)
{
}

static int recovery_status_pwm_init(struct recovery_status_led_ctrl *ctrl)
{
	return -ENOSYS;
}
#endif

static void recovery_status_led_release(struct recovery_status_led_ctrl *ctrl)
{
	recovery_status_pwm_shutdown(ctrl);
	memset(ctrl, 0, sizeof(*ctrl));
}

static int recovery_status_led_init(struct recovery_status_led_ctrl *ctrl)
{
	int ret;

	memset(ctrl, 0, sizeof(*ctrl));
	ctrl->start_ms = get_timer(0);

	ret = recovery_status_pwm_init(ctrl);
	if (ret)
		return ret;

	return 0;
}

/* The board maps PWM 1 to green. Leave the fan (PWM 3) alone. */
bool sbe1v1k_reset_pressed(struct udevice *btn)
{
	struct recovery_status_led_ctrl leds;
	struct recovery_status_pwm_led *green = NULL;
	ulong start, elapsed;
	ulong phase = ~0UL;
	int i;
	bool pressed = false;

	if (!recovery_board_is_sbe1v1k())
		return button_get_state(btn) == BUTTON_ON;

	if (!recovery_status_led_init(&leds)) {
		for (i = 0; i < leds.pwm_count; i++) {
			if (leds.pwm_leds[i].channel == 1)
				green = &leds.pwm_leds[i];
		}
	}

	puts("Reset: hold during green blink (5s) for HTTP recovery\n");
	start = get_timer(0);
	while ((elapsed = get_timer(start)) < 5000) {
		recovery_watchdog_poll();
		if (green && phase != elapsed / 250) {
			phase = elapsed / 250;
			pwm_set_config(green->pwm, green->channel, green->period_ns,
				       phase % 2 ? 0 : green->period_ns / 2);
		}
		/* Also accept a hold begun during the assistant's TFTP transfer. */
		if (button_get_state(btn) == BUTTON_ON) {
			mdelay(60);
			if (button_get_state(btn) == BUTTON_ON) {
				pressed = true;
				break;
			}
		}
		mdelay(10);
	}
	recovery_status_led_release(&leds);
	return pressed;
}

static u32 recovery_status_led_breath_fp(ulong elapsed)
{
	ulong phase, ramp;
	u32 delta;

	phase = elapsed % RECOVERY_STATUS_BREATHE_PERIOD_MS;
	ramp = phase < RECOVERY_STATUS_BREATHE_HALF_MS ?
	       phase : RECOVERY_STATUS_BREATHE_PERIOD_MS - phase;
	delta = RECOVERY_STATUS_BRIGHTNESS_FP - RECOVERY_STATUS_BREATHE_MIN_FP;

	return RECOVERY_STATUS_BREATHE_MIN_FP +
	       (delta * ramp * ramp +
		(RECOVERY_STATUS_BREATHE_HALF_MS *
		 RECOVERY_STATUS_BREATHE_HALF_MS) / 2) /
	       (RECOVERY_STATUS_BREATHE_HALF_MS *
		RECOVERY_STATUS_BREATHE_HALF_MS);
}

static ulong recovery_status_led_position_fp(int led_count, ulong elapsed)
{
	ulong range_fp, phase;
	int span;

	if (led_count <= 1)
		return 0;

	span = led_count - 1;
	range_fp = span * RECOVERY_STATUS_BRIGHTNESS_FP;
	phase = elapsed % (2 * span * RECOVERY_STATUS_SWEEP_STEP_MS);

	if (phase <= span * RECOVERY_STATUS_SWEEP_STEP_MS)
		return phase * RECOVERY_STATUS_BRIGHTNESS_FP /
		       RECOVERY_STATUS_SWEEP_STEP_MS;

	phase -= span * RECOVERY_STATUS_SWEEP_STEP_MS;

	return range_fp - (phase * RECOVERY_STATUS_BRIGHTNESS_FP /
			   RECOVERY_STATUS_SWEEP_STEP_MS);
}

static u32 recovery_status_led_duty_fp(int led_count, int idx, ulong elapsed)
{
	ulong center_fp, pwm_phase;
	u32 breath_fp, weight_fp, dist_fp;
	ulong led_pos_fp;

	center_fp = recovery_status_led_position_fp(led_count, elapsed);
	led_pos_fp = idx * RECOVERY_STATUS_BRIGHTNESS_FP;
	dist_fp = center_fp > led_pos_fp ? center_fp - led_pos_fp :
					  led_pos_fp - center_fp;
	if (dist_fp >= RECOVERY_STATUS_OVERLAP_FP)
		return 0;

	weight_fp = (RECOVERY_STATUS_OVERLAP_FP - dist_fp) *
		    RECOVERY_STATUS_BRIGHTNESS_FP / RECOVERY_STATUS_OVERLAP_FP;
	weight_fp = weight_fp * weight_fp / RECOVERY_STATUS_BRIGHTNESS_FP;
	breath_fp = recovery_status_led_breath_fp(elapsed);
	pwm_phase = weight_fp * breath_fp;
	pwm_phase = (pwm_phase + RECOVERY_STATUS_BRIGHTNESS_FP / 2) /
		    RECOVERY_STATUS_BRIGHTNESS_FP;

	return min_t(u32, pwm_phase, RECOVERY_STATUS_BRIGHTNESS_FP);
}

#if CONFIG_IS_ENABLED(DM_PWM)
static void recovery_status_pwm_poll(struct recovery_status_led_ctrl *ctrl,
				     ulong now, ulong elapsed)
{
	int i;

	if (!ctrl->use_pwm || !ctrl->pwm_count)
		return;

	if (ctrl->last_pwm_update &&
	    now - ctrl->last_pwm_update < RECOVERY_STATUS_HW_PWM_UPDATE_MS)
		return;

	ctrl->last_pwm_update = now;

	for (i = 0; i < ctrl->pwm_count; i++) {
		struct recovery_status_pwm_led *led = &ctrl->pwm_leds[i];
		u32 duty_fp;
		u64 duty_ns;

		if (!led->valid)
			continue;

		duty_fp = recovery_status_led_duty_fp(ctrl->pwm_count, i,
						      elapsed);
		duty_ns = (u64)led->period_ns * duty_fp /
			  RECOVERY_STATUS_BRIGHTNESS_FP;
		pwm_set_config(led->pwm, led->channel, led->period_ns, duty_ns);
	}
}
#else
static void recovery_status_pwm_poll(struct recovery_status_led_ctrl *ctrl,
				     ulong now, ulong elapsed)
{
}
#endif

static void recovery_status_led_poll(struct recovery_status_led_ctrl *ctrl)
{
	ulong elapsed, now;

	if (!ctrl->use_pwm)
		return;

	now = get_timer(0);
	elapsed = now - ctrl->start_ms;
	recovery_status_pwm_poll(ctrl, now, elapsed);
}

static void recovery_status_led_stop(struct recovery_status_led_ctrl *ctrl)
{
	if (!ctrl->use_pwm)
		return;

	recovery_status_pwm_shutdown(ctrl);
}

enum recovery_dhcp_request_verdict {
	RECOVERY_DHCP_REQUEST_ACK = 0,
	RECOVERY_DHCP_REQUEST_NAK,
	RECOVERY_DHCP_REQUEST_IGNORE,
};

static int recovery_dhcp_get_option(const u8 *pkt, int pkt_len, u8 code,
				    const u8 **value, u8 *value_len)
{
	int off = DHCP_OPTIONS_OFS;

	while (off < pkt_len) {
		u8 opt, opt_len;

		opt = pkt[off++];
		if (opt == DHCP_OPTION_PAD)
			continue;
		if (opt == DHCP_OPTION_END)
			return -ENOENT;
		if (off >= pkt_len)
			break;

		opt_len = pkt[off++];
		if (off + opt_len > pkt_len)
			break;

		if (opt == code) {
			if (value)
				*value = pkt + off;
			if (value_len)
				*value_len = opt_len;
			return 0;
		}

		off += opt_len;
	}

	return -EINVAL;
}

static int recovery_dhcp_get_u8_option(const u8 *pkt, int pkt_len, u8 code,
				       u8 *value)
{
	const u8 *opt;
	u8 opt_len;
	int ret;

	ret = recovery_dhcp_get_option(pkt, pkt_len, code, &opt, &opt_len);
	if (ret)
		return ret;
	if (opt_len != sizeof(*value))
		return -EINVAL;

	*value = opt[0];
	return 0;
}

static int recovery_dhcp_get_ip4_option(const u8 *pkt, int pkt_len, u8 code,
					ip4_addr_t *addr)
{
	const u8 *opt;
	u8 opt_len;
	int ret;

	ret = recovery_dhcp_get_option(pkt, pkt_len, code, &opt, &opt_len);
	if (ret)
		return ret;
	if (opt_len != sizeof(addr->addr))
		return -EINVAL;

	memcpy(&addr->addr, opt, sizeof(addr->addr));
	return 0;
}

static int recovery_dhcp_put_option_head(u8 *options, int off, u8 code, u8 len)
{
	if (off < 0 || off + 2 + len > DHCP_OPTIONS_LEN)
		return -ENOSPC;

	options[off++] = code;
	options[off++] = len;

	return off;
}

static int recovery_dhcp_put_u8_option(u8 *options, int off, u8 code, u8 value)
{
	off = recovery_dhcp_put_option_head(options, off, code, sizeof(value));
	if (off < 0)
		return off;

	options[off++] = value;
	return off;
}

static int recovery_dhcp_put_u32_option(u8 *options, int off, u8 code, u32 value)
{
	u32 be_value = lwip_htonl(value);

	off = recovery_dhcp_put_option_head(options, off, code,
					    sizeof(be_value));
	if (off < 0)
		return off;

	memcpy(options + off, &be_value, sizeof(be_value));
	return off + sizeof(be_value);
}

static int recovery_dhcp_put_ip4_option(u8 *options, int off, u8 code,
					const ip4_addr_t *addr)
{
	off = recovery_dhcp_put_option_head(options, off, code,
					    sizeof(addr->addr));
	if (off < 0)
		return off;

	memcpy(options + off, &addr->addr, sizeof(addr->addr));
	return off + sizeof(addr->addr);
}

static void recovery_dhcp_finalize_options(struct pbuf *p, struct dhcp_msg *msg,
					   int opt_len)
{
	msg->options[opt_len++] = DHCP_OPTION_END;

	while (((opt_len < DHCP_MIN_OPTIONS_LEN) || (opt_len & 3)) &&
	       opt_len < DHCP_OPTIONS_LEN)
		msg->options[opt_len++] = DHCP_OPTION_PAD;

	pbuf_realloc(p, sizeof(*msg) - DHCP_OPTIONS_LEN + opt_len);
}

static enum recovery_dhcp_request_verdict
recovery_dhcp_classify_request(struct recovery_dhcp_server *srv,
			       const struct dhcp_msg *req,
			       const u8 *pkt, int pkt_len)
{
	ip4_addr_t option_ip, ciaddr;
	bool has_server_id, has_requested_ip;

	has_server_id = !recovery_dhcp_get_ip4_option(pkt, pkt_len,
						      DHCP_OPTION_SERVER_ID,
						      &option_ip);
	if (has_server_id) {
		if (!ip4_addr_eq(&option_ip, &srv->server_ip))
			return RECOVERY_DHCP_REQUEST_IGNORE;
	}

	has_requested_ip = !recovery_dhcp_get_ip4_option(pkt, pkt_len,
							 DHCP_OPTION_REQUESTED_IP,
							 &option_ip);
	if (has_requested_ip) {
		return ip4_addr_eq(&option_ip, &srv->client_ip) ?
			RECOVERY_DHCP_REQUEST_ACK :
			RECOVERY_DHCP_REQUEST_NAK;
	}

	ciaddr.addr = req->ciaddr.addr;
	if (!ip4_addr_isany(&ciaddr)) {
		return ip4_addr_eq(&ciaddr, &srv->client_ip) ?
			RECOVERY_DHCP_REQUEST_ACK :
			RECOVERY_DHCP_REQUEST_NAK;
	}

	return RECOVERY_DHCP_REQUEST_ACK;
}

static int recovery_dhcp_send_reply(struct recovery_dhcp_server *srv,
				    const struct dhcp_msg *req,
				    u8 message_type)
{
	struct pbuf *p;
	struct dhcp_msg *reply;
	ip_addr_t src_addr;
	ip_addr_t reply_addr;
	int opt_len;
	err_t err;

	static u32 dhcp_tx_log_count;

	p = pbuf_alloc(PBUF_TRANSPORT, sizeof(*reply), PBUF_RAM);
	if (!p)
		return -ENOMEM;

	reply = p->payload;
	memset(reply, 0, sizeof(*reply));

	reply->op = DHCP_BOOTREPLY;
	reply->htype = req->htype;
	reply->hlen = req->hlen;
	reply->hops = req->hops;
	reply->xid = req->xid;
	reply->secs = req->secs;
	reply->flags = req->flags | lwip_htons(0x8000);
	if (message_type != DHCP_NAK)
		reply->yiaddr.addr = srv->client_ip.addr;
	reply->siaddr.addr = 0;
	reply->giaddr = req->giaddr;
	memcpy(reply->chaddr, req->chaddr, DHCP_CHADDR_LEN);
	reply->cookie = PP_HTONL(DHCP_MAGIC_COOKIE);

	opt_len = 0;
	opt_len = recovery_dhcp_put_u8_option(reply->options, opt_len,
					      DHCP_OPTION_MESSAGE_TYPE,
					      message_type);
	opt_len = recovery_dhcp_put_ip4_option(reply->options, opt_len,
					       DHCP_OPTION_SERVER_ID,
					       &srv->server_ip);
	if (message_type != DHCP_NAK) {
		opt_len = recovery_dhcp_put_u32_option(reply->options, opt_len,
						       DHCP_OPTION_LEASE_TIME,
						       RECOVERY_DHCP_LEASE_SECS);
		opt_len = recovery_dhcp_put_ip4_option(reply->options, opt_len,
						       DHCP_OPTION_SUBNET_MASK,
						       &srv->netmask);
		opt_len = recovery_dhcp_put_ip4_option(reply->options, opt_len,
						       DHCP_OPTION_ROUTER,
						       &srv->router);
		opt_len = recovery_dhcp_put_ip4_option(reply->options, opt_len,
						       DHCP_OPTION_DNS_SERVER,
						       &srv->dns);
		opt_len = recovery_dhcp_put_ip4_option(reply->options, opt_len,
						       DHCP_OPTION_BROADCAST,
						       &srv->broadcast);
	}
	if (opt_len < 0) {
		pbuf_free(p);
		return opt_len;
	}

	recovery_dhcp_finalize_options(p, reply, opt_len);

	reply_addr = *IP_ADDR_BROADCAST;

	ip_addr_copy_from_ip4(src_addr, srv->server_ip);
	err = udp_sendto_if_src(srv->pcb, p, &reply_addr,
				LWIP_IANA_PORT_DHCP_CLIENT, srv->netif,
				&src_addr);

	if (recovery_debug_enabled() && dhcp_tx_log_count < 16) {
		printf("DHCP TX type=%u xid=0x%08x to %s rc=%d\n",
		       message_type, lwip_ntohl(req->xid),
		       ip4addr_ntoa(&srv->client_ip), err);
		dhcp_tx_log_count++;
	}

	pbuf_free(p);

	return err == ERR_OK ? 0 : -EIO;
}

static void recovery_dhcp_recv(void *arg, struct udp_pcb *pcb, struct pbuf *p,
			       const ip_addr_t *addr, u16_t port)
{
	struct recovery_dhcp_server *srv = arg;
	const struct dhcp_msg *req;
	u8 pkt[RECOVERY_DHCP_MAX_MSG_LEN];
	u8 message_type;
	int copy_len, pkt_len;
	static u32 dhcp_rx_log_count;

	(void)pcb;

	if (!p)
		return;

	if (port != LWIP_IANA_PORT_DHCP_CLIENT)
		goto out;

	copy_len = p->tot_len;
	if (copy_len > sizeof(pkt))
		copy_len = sizeof(pkt);

	pkt_len = pbuf_copy_partial(p, pkt, copy_len, 0);
	if (pkt_len < DHCP_OPTIONS_OFS)
		goto out;

	req = (const struct dhcp_msg *)pkt;
	if (req->op != DHCP_BOOTREQUEST ||
	    req->htype != LWIP_IANA_HWTYPE_ETHERNET ||
	    req->hlen != ARP_HLEN ||
	    req->cookie != PP_HTONL(DHCP_MAGIC_COOKIE))
		goto out;

	if (recovery_dhcp_get_u8_option(pkt, pkt_len, DHCP_OPTION_MESSAGE_TYPE,
					&message_type))
		goto out;

	if (recovery_debug_enabled() && dhcp_rx_log_count < 16) {
		printf("DHCP RX type=%u xid=0x%08x from %s:%u len=%d\n",
		       message_type, lwip_ntohl(req->xid), ipaddr_ntoa(addr),
		       port, pkt_len);
		dhcp_rx_log_count++;
	}

	switch (message_type) {
	case DHCP_DISCOVER:
		recovery_dhcp_send_reply(srv, req, DHCP_OFFER);
		break;
	case DHCP_REQUEST:
		switch (recovery_dhcp_classify_request(srv, req, pkt, pkt_len)) {
		case RECOVERY_DHCP_REQUEST_ACK:
			recovery_dhcp_send_reply(srv, req, DHCP_ACK);
			break;
		case RECOVERY_DHCP_REQUEST_NAK:
			recovery_dhcp_send_reply(srv, req, DHCP_NAK);
			break;
		default:
			break;
		}
		break;
	default:
		break;
	}

out:
	pbuf_free(p);
}

static int recovery_dhcp_server_init(struct recovery_dhcp_server *srv,
				     struct netif *netif)
{
	char server_ip[IP4ADDR_STRLEN_MAX];
	char client_ip[IP4ADDR_STRLEN_MAX];
	char netmask[IP4ADDR_STRLEN_MAX];
	char router[IP4ADDR_STRLEN_MAX];
	char broadcast[IP4ADDR_STRLEN_MAX];
	err_t err;

	memset(srv, 0, sizeof(*srv));

	srv->netif = netif;
	ip4_addr_copy(srv->server_ip, *netif_ip4_addr(netif));
	ip4_addr_copy(srv->netmask, *netif_ip4_netmask(netif));
	ip4_addr_copy(srv->router, *netif_ip4_gw(netif));
	ip4_addr_copy(srv->dns, *netif_ip4_addr(netif));

	if (ip4_addr_isany(&srv->router))
		ip4_addr_copy(srv->router, srv->server_ip);

	if (!ip4addr_aton(RECOVERY_DHCP_CLIENT_IPADDR, &srv->client_ip))
		return -EINVAL;

	if (ip4_addr_isany(&srv->netmask)) {
		if (!ip4addr_aton(RECOVERY_DHCP_BROADCAST_IPADDR, &srv->broadcast))
			return -EINVAL;
	} else {
		srv->broadcast.addr = (srv->server_ip.addr & srv->netmask.addr) |
				      ~srv->netmask.addr;
	}

	srv->pcb = udp_new();
	if (!srv->pcb)
		return -ENOMEM;

	ip_set_option(srv->pcb, SOF_BROADCAST);

	err = udp_bind(srv->pcb, IP4_ADDR_ANY, LWIP_IANA_PORT_DHCP_SERVER);
	if (err != ERR_OK) {
		udp_remove(srv->pcb);
		srv->pcb = NULL;
		return -EIO;
	}

	udp_bind_netif(srv->pcb, netif);
	udp_recv(srv->pcb, recovery_dhcp_recv, srv);

	recovery_debug_printf("DHCP recovery server: %s/67 -> offer %s mask %s gw %s bcast %s\n",
			      ip4addr_ntoa_r(&srv->server_ip, server_ip,
					     sizeof(server_ip)),
			      ip4addr_ntoa_r(&srv->client_ip, client_ip,
					     sizeof(client_ip)),
			      ip4addr_ntoa_r(&srv->netmask, netmask,
					     sizeof(netmask)),
			      ip4addr_ntoa_r(&srv->router, router,
					     sizeof(router)),
			      ip4addr_ntoa_r(&srv->broadcast, broadcast,
					     sizeof(broadcast)));

	return 0;
}

static void recovery_dhcp_server_stop(struct recovery_dhcp_server *srv)
{
	if (srv->pcb)
		udp_remove(srv->pcb);

	memset(srv, 0, sizeof(*srv));
}

static int recovery_led_init(struct recovery_led_ctrl *ctrl)
{
	ofnode mdio_node;
	int i, ret;

	memset(ctrl, 0, sizeof(*ctrl));

	/* Make sure PHY LED mux is disabled so software can own the lines. */
	recovery_clrsetbits_le32(RECOVERY_CHIP_SCU_BASE + RECOVERY_REG_GPIO_2ND_I2C_MODE,
				 RECOVERY_GPIO_LAN0_LED0_MODE_MASK |
				 RECOVERY_GPIO_LAN0_LED1_MODE_MASK |
				 RECOVERY_GPIO_LAN1_LED0_MODE_MASK |
				 RECOVERY_GPIO_LAN1_LED1_MODE_MASK, 0);

	for (i = 0; i < RECOVERY_LED_PORTS; i++) {
		recovery_gpio_prepare_output(recovery_green_led_gpios[i]);
		recovery_gpio_prepare_output(recovery_yellow_led_gpios[i]);
		recovery_led_set_pin(recovery_green_led_gpios[i], 0);
		recovery_led_set_pin(recovery_yellow_led_gpios[i], 0);
	}

	mdio_node = ofnode_path("/soc/switch@1fb58000/mdio");
	if (!ofnode_valid(mdio_node))
		return 0;

	ret = uclass_get_device_by_ofnode(UCLASS_MDIO, mdio_node, &ctrl->mdio_dev);
	if (ret)
		ctrl->mdio_dev = NULL;

	return 0;
}

static int recovery_led_phy_speed(struct recovery_led_ctrl *ctrl, int idx)
{
	int bmcr, bmsr, stat1000, ctrl1000, lpa;

	if (!ctrl->mdio_dev || idx >= ARRAY_SIZE(recovery_led_phy_addrs))
		return 0;

	bmsr = dm_mdio_read(ctrl->mdio_dev, recovery_led_phy_addrs[idx],
			    MDIO_DEVAD_NONE, MII_BMSR);
	if (bmsr < 0)
		return 0;

	bmsr = dm_mdio_read(ctrl->mdio_dev, recovery_led_phy_addrs[idx],
			    MDIO_DEVAD_NONE, MII_BMSR);
	if (bmsr < 0)
		return 0;

	if (!(bmsr & BMSR_LSTATUS))
		return 0;

	bmcr = dm_mdio_read(ctrl->mdio_dev, recovery_led_phy_addrs[idx],
			    MDIO_DEVAD_NONE, MII_BMCR);
	if (bmcr < 0)
		return 0;

	if (!(bmcr & BMCR_ANENABLE)) {
		if (bmcr & BMCR_SPEED1000)
			return SPEED_1000;
		if (bmcr & BMCR_SPEED100)
			return SPEED_100;

		return SPEED_10;
	}

	stat1000 = dm_mdio_read(ctrl->mdio_dev, recovery_led_phy_addrs[idx],
				MDIO_DEVAD_NONE, MII_STAT1000);
	ctrl1000 = dm_mdio_read(ctrl->mdio_dev, recovery_led_phy_addrs[idx],
				MDIO_DEVAD_NONE, MII_CTRL1000);
	if (stat1000 >= 0 && ctrl1000 >= 0) {
		stat1000 &= ctrl1000 << 2;
		if (stat1000 & (PHY_1000BTSR_1000FD | PHY_1000BTSR_1000HD))
			return SPEED_1000;
	}

	lpa = dm_mdio_read(ctrl->mdio_dev, recovery_led_phy_addrs[idx],
			   MDIO_DEVAD_NONE, MII_ADVERTISE);
	if (lpa < 0)
		return SPEED_10;

	bmsr = dm_mdio_read(ctrl->mdio_dev, recovery_led_phy_addrs[idx],
			    MDIO_DEVAD_NONE, MII_LPA);
	if (bmsr < 0)
		return SPEED_10;

	lpa &= bmsr;
	if (lpa & (LPA_100FULL | LPA_100HALF))
		return SPEED_100;

	return SPEED_10;
}

static void recovery_led_poll(struct recovery_led_ctrl *ctrl)
{
	ulong now;
	int i, speed;

	now = get_timer(0);
	if (ctrl->last_poll && now - ctrl->last_poll < RECOVERY_LED_POLL_MS)
		return;

	ctrl->last_poll = now;

	for (i = 0; i < RECOVERY_LED_PORTS; i++) {
		speed = recovery_led_phy_speed(ctrl, i);
		recovery_led_set_pin(recovery_green_led_gpios[i],
				     speed == SPEED_1000);
		recovery_led_set_pin(recovery_yellow_led_gpios[i],
				     speed == SPEED_10 || speed == SPEED_100);
	}
}

static void recovery_service_runtime(struct recovery_status_led_ctrl *status_leds);

static bool recovery_backend_is_mmc(void)
{
	const char *backend = env_get("recovery_backend");

	if (recovery_board_is_sbe1v1k())
		return true;

	return backend && (!strcasecmp(backend, "mmc") ||
			   !strcasecmp(backend, "emmc"));
}

static const char *recovery_mmcdev(void)
{
	const char *dev = env_get("recovery_mmcdev");

	if (!dev)
		dev = env_get("mmcdev");

	return dev ?: "0";
}

static unsigned long recovery_uboot_limit(void)
{
	return env_get_hex("recovery_uboot_max", RECOVERY_MAX_UBOOT_SIZE_MMC);
}

static bool recovery_string_is_uint(const char *s)
{
	if (!s || !*s)
		return false;

	while (*s) {
		if (*s < '0' || *s > '9')
			return false;
		s++;
	}

	return true;
}

static int recovery_format_mmc_part_spec(const char *spec, char *buf,
					 size_t buf_len)
{
	const char *sep;
	size_t dev_len;
	int len;

	if (!spec || !*spec)
		return -EINVAL;

	if (strchr(spec, '#')) {
		strlcpy(buf, spec, buf_len);
		return 0;
	}

	sep = strchr(spec, ':');
	if (sep && !recovery_string_is_uint(sep + 1)) {
		dev_len = sep - spec;
		if (dev_len >= buf_len)
			return -ENOSPC;

		memcpy(buf, spec, dev_len);
		buf[dev_len] = '#';
		strlcpy(buf + dev_len + 1, sep + 1, buf_len - dev_len - 1);
		return 0;
	}

	if (sep) {
		strlcpy(buf, spec, buf_len);
		return 0;
	}

	len = snprintf(buf, buf_len, "%s#%s", recovery_mmcdev(), spec);
	if (len < 0 || len >= buf_len)
		return -ENOSPC;

	return 0;
}

/*
 * Resolve GPT labels by walking the table directly.  Some SBE1V1K builds can
 * print entries beyond the factory prefix but fail the generic name helper
 * for those same entries.  This still uses the on-device GPT, and callers
 * validate the resulting partition geometry before any destructive action.
 */
static int recovery_get_mmc_part_by_name(const char *part_spec,
					 struct blk_desc **desc,
					 struct disk_partition *part)
{
	const char *name = strchr(part_spec, '#');
	char dev_spec[32];
	size_t dev_len;
	int part_num;
	int ret;

	if (!name || !name[1])
		return -EINVAL;

	dev_len = name - part_spec;
	if (!dev_len || dev_len >= sizeof(dev_spec))
		return -ENOSPC;
	memcpy(dev_spec, part_spec, dev_len);
	dev_spec[dev_len] = '\0';
	name++;

	ret = blk_get_device_by_str("mmc", dev_spec, desc);
	if (ret < 0)
		return ret;

	for (part_num = 1; part_num <= MAX_SEARCH_PARTITIONS; part_num++) {
		ret = part_get_info(*desc, part_num, part);
		if (ret)
			continue;
		if (!strcmp(name, (const char *)part->name))
			return 0;
	}

	return -ENOENT;
}

static int recovery_get_mmc_part_ex(const char *spec, struct blk_desc **desc,
				    struct disk_partition *part, bool quiet)
{
	char part_spec[96];
	int ret;

	ret = recovery_format_mmc_part_spec(spec, part_spec, sizeof(part_spec));
	if (ret)
		return ret;

	if (strchr(part_spec, '#'))
		ret = recovery_get_mmc_part_by_name(part_spec, desc, part);
	else
		ret = part_get_info_by_dev_and_name_or_num("mmc", part_spec, desc,
							   part, false);
	if (ret < 0 && !quiet)
		printf("Failed to resolve eMMC partition '%s': %d\n",
		       part_spec, ret);

	return ret < 0 ? ret : 0;
}

static int recovery_get_mmc_part(const char *spec, struct blk_desc **desc,
				 struct disk_partition *part)
{
	return recovery_get_mmc_part_ex(spec, desc, part, false);
}

static unsigned long long
recovery_mmc_part_bytes(const struct disk_partition *part)
{
	return (unsigned long long)part->size *
	       (unsigned long long)part->blksz;
}

static bool recovery_data_range_ok(const void *base, size_t total,
				   const void *data, size_t size)
{
	uintptr_t b = (uintptr_t)base;
	uintptr_t d = (uintptr_t)data;

	if (d < b)
		return false;
	if (size > total)
		return false;
	if (d - b > total - size)
		return false;

	return true;
}

struct recovery_image_part {
	const void *data;
	size_t size;
};

struct recovery_tar_header {
	char name[100];
	char mode[8];
	char uid[8];
	char gid[8];
	char size[12];
	char mtime[12];
	char chksum[8];
	char typeflag;
	char linkname[100];
	char magic[6];
	char version[2];
	char uname[32];
	char gname[32];
	char devmajor[8];
	char devminor[8];
	char prefix[155];
	char padding[12];
};

static bool recovery_tar_header_empty(const struct recovery_tar_header *hdr)
{
	const u8 *p = (const u8 *)hdr;
	int i;

	for (i = 0; i < 512; i++) {
		if (p[i])
			return false;
	}

	return true;
}

static int recovery_tar_octal(const char *field, size_t len, size_t *value)
{
	size_t v = 0;
	size_t i;

	for (i = 0; i < len; i++) {
		char c = field[i];

		if (c == '\0' || c == ' ')
			break;
		if (c < '0' || c > '7')
			return -EINVAL;
		if (v > ((size_t)-1 - (c - '0')) / 8)
			return -EOVERFLOW;
		v = (v << 3) + c - '0';
	}

	*value = v;
	return 0;
}

static int recovery_tar_verify_checksum(const struct recovery_tar_header *hdr)
{
	const u8 *bytes = (const u8 *)hdr;
	size_t expected;
	unsigned int checksum = 0;
	size_t i;

	if (RECOVERY_TAR_CHKSUM_OFF + RECOVERY_TAR_CHKSUM_LEN >
	    sizeof(*hdr))
		return -EINVAL;
	if (recovery_tar_octal(hdr->chksum, sizeof(hdr->chksum), &expected))
		return -EINVAL;

	for (i = 0; i < sizeof(*hdr); i++) {
		if (i >= RECOVERY_TAR_CHKSUM_OFF &&
		    i < RECOVERY_TAR_CHKSUM_OFF + RECOVERY_TAR_CHKSUM_LEN)
			checksum += ' ';
		else
			checksum += bytes[i];
	}

	return checksum == expected ? 0 : -EBADMSG;
}

static void recovery_qwrt_button_reset(void)
{
	qwrt_button_presses = 0;
}

static void recovery_qwrt_button_init(void)
{
#if !IS_ENABLED(CONFIG_BUTTON)
	qwrt_button_unlocked = false;
	qwrt_button_available = false;
	qwrt_button = NULL;
	qwrt_button_last_state = BUTTON_OFF;
	recovery_qwrt_button_reset();
	return;
#else
	int ret;

	qwrt_button_unlocked = false;
	qwrt_button_available = false;
	qwrt_button = NULL;
	qwrt_button_last_state = BUTTON_OFF;
	recovery_qwrt_button_reset();

	if (!recovery_board_is_sbe1v1k())
		return;

	ret = button_get_by_label("reset", &qwrt_button);
	if (!ret && qwrt_button) {
		qwrt_button_available = true;
		qwrt_button_last_state = button_get_state(qwrt_button);
		if (qwrt_button_last_state < BUTTON_OFF ||
		    qwrt_button_last_state >= BUTTON_COUNT)
			qwrt_button_last_state = BUTTON_OFF;
	}
#endif
}

static void recovery_qwrt_button_poll(void)
{
#if !IS_ENABLED(CONFIG_BUTTON)
	return;
#else
	enum button_state_t state;
	unsigned int i;
	ulong now;

	if (!qwrt_button_available || qwrt_button_unlocked)
		return;

	state = button_get_state(qwrt_button);
	if (state < BUTTON_OFF || state >= BUTTON_COUNT)
		return;

	if (state == BUTTON_ON && qwrt_button_last_state == BUTTON_OFF) {
		now = get_timer(0);
		/* Keep the last five rising edges, even across a failed attempt. */
		if (qwrt_button_presses == RECOVERY_QWRT_BUTTON_PRESSES) {
			for (i = 1; i < qwrt_button_presses; i++)
				qwrt_press_times[i - 1] = qwrt_press_times[i];
			qwrt_button_presses--;
		}
		qwrt_press_times[qwrt_button_presses++] = now;
		if (qwrt_button_presses == RECOVERY_QWRT_BUTTON_PRESSES &&
		    now - qwrt_press_times[0] <= RECOVERY_QWRT_BUTTON_WINDOW_MS) {
			qwrt_button_unlocked = true;
			/* One-shot session capability; do not persist it in eMMC. */
			recovery_debug_printf("QWRT partition profile unlocked for this recovery session\n");
		}
	}

	qwrt_button_last_state = state;
#endif
}

static const char *
recovery_sbe1v1k_layout_name(enum recovery_sbe1v1k_layout layout)
{
	switch (layout) {
	case RECOVERY_SBE1V1K_LAYOUT_FACTORY:
		return "factory";
	case RECOVERY_SBE1V1K_LAYOUT_MAINLINE:
		return "mainline";
	case RECOVERY_SBE1V1K_LAYOUT_EXPANDED:
		return "expanded";
	case RECOVERY_SBE1V1K_LAYOUT_QWRT:
		return "qwrt";
	case RECOVERY_SBE1V1K_LAYOUT_LARGE:
		return "large";
	default:
		return "unknown";
	}
}

static int recovery_verify_fit_payload(const void *fit, size_t payload_size)
{
	const void *data;
	size_t fit_size;
	size_t data_size;
	int images, node, ret;

	ret = fit_check_format(fit, payload_size);
	if (ret) {
		printf("Payload must be a complete FIT image: %d\n", ret);
		return ret;
	}

	fit_size = fit_get_size(fit);
	if (!fit_size || fit_size > payload_size) {
		printf("FIT payload is truncated\n");
		return -EINVAL;
	}

	images = fdt_path_offset(fit, FIT_IMAGES_PATH);
	if (images < 0)
		return images;

	fdt_for_each_subnode(node, fit, images) {
		ret = fit_image_get_data(fit, node, &data, &data_size);
		if (ret || !recovery_data_range_ok(fit, payload_size,
						   data, data_size)) {
			printf("FIT image data is missing or outside the payload\n");
			return ret ?: -EINVAL;
		}
	}

	if (!fit_all_image_verify(fit)) {
		printf("FIT image hash verification failed\n");
		return -EBADMSG;
	}

	return 0;
}

static int
recovery_validate_sbe1v1k_kernel_fit(const struct recovery_image_part *kernel, bool spectrum)
{
	const void *dtb;
	size_t size;
	void *aligned;
	u8 type, os, arch;
	int conf, node, ret;

	ret = recovery_verify_fit_payload(kernel->data, kernel->size);
	if (ret)
		return ret;

	conf = fit_conf_get_node(kernel->data, NULL);
	if (conf < 0) {
		printf("SBE1V1K kernel FIT has no usable default configuration: %d\n",
		       conf);
		return conf;
	}

	node = fit_conf_get_prop_node(kernel->data, conf,
				      FIT_KERNEL_PROP, IH_PHASE_NONE);
	if (node < 0) {
		printf("SBE1V1K kernel FIT default configuration has no kernel: %d\n",
		       node);
		return node;
	}

	if (fit_image_get_type(kernel->data, node, &type) ||
	    fit_image_get_os(kernel->data, node, &os) ||
	    fit_image_get_arch(kernel->data, node, &arch) ||
	    type != IH_TYPE_KERNEL || os != IH_OS_LINUX ||
	    arch != IH_ARCH_ARM64) {
		printf("SBE1V1K FIT kernel must be type=kernel, os=linux, arch=arm64\n");
		return -ENOEXEC;
	}

	/* Embedded FDT data can be only 4-byte aligned inside the FIT. */
	node = fit_conf_get_prop_node(kernel->data, conf, FIT_FDT_PROP, IH_PHASE_NONE);
	if (node < 0 || fit_image_get_data(kernel->data, node, &dtb, &size) ||
	    !recovery_data_range_ok(kernel->data, kernel->size, dtb, size) ||
	    size < sizeof(struct fdt_header))
		return -ENOEXEC;
	aligned = malloc(size);
	if (!aligned)
		return -ENOMEM;
	memcpy(aligned, dtb, size);
	ret = fdt_check_full(aligned, size) ||
	      (fdt_node_check_compatible(aligned, 0, "askey,sbe1v1k") &&
	       (!spectrum || fdt_node_check_compatible(aligned, 0, "spectrum,sbe1v1k")));
	free(aligned);
	return ret ? -ENOEXEC : 0;
}

static int
recovery_validate_sbe1v1k_rootfs(const struct recovery_image_part *rootfs)
{
	const u8 *data = rootfs->data;
	u64 bytes_used;

	if (rootfs->size < RECOVERY_SQUASHFS_HEADER_MIN ||
	    get_unaligned_le32(data) != RECOVERY_SQUASHFS_MAGIC ||
	    get_unaligned_le16(data + RECOVERY_SQUASHFS_MAJOR_OFF) !=
					      RECOVERY_SQUASHFS_MAJOR) {
		printf("SBE1V1K rootfs payload must be a SquashFS v4 image\n");
		return -ENOEXEC;
	}

	bytes_used = get_unaligned_le64(data + RECOVERY_SQUASHFS_BYTES_OFF);
	if (bytes_used < RECOVERY_SQUASHFS_HEADER_MIN || bytes_used > rootfs->size) {
		printf("SBE1V1K SquashFS payload is truncated or invalid\n");
		return -EINVAL;
	}

	recovery_debug_printf("SBE1V1K SquashFS validation passed\n");
	return 0;
}

static void
recovery_mmc_update_erase_progress(struct recovery_status_led_ctrl *status_leds,
				   u32 progress_base, lbaint_t done,
				   lbaint_t total)
{
	unsigned long long steps;

	if (!total)
		steps = RECOVERY_MMC_ERASE_PROGRESS_STEPS;
	else
		steps = (unsigned long long)done *
			RECOVERY_MMC_ERASE_PROGRESS_STEPS / total;
	if (steps > RECOVERY_MMC_ERASE_PROGRESS_STEPS)
		steps = RECOVERY_MMC_ERASE_PROGRESS_STEPS;

	prog_erase_done = progress_base + steps;
	prog_done = prog_erase_done + prog_write_done;
	recovery_service_runtime(status_leds);
}

/* Even a failed first erase or zero-fill may have changed the medium. */
static void recovery_mmc_begin_erase(void)
{
	storage_touched = true;
	if (update_fit)
		boot_ready = false;
	prog_phase = 1;
}

static int recovery_mmc_zero_part(const char *spec,
				  struct recovery_status_led_ctrl *status_leds,
				  struct blk_desc *desc,
				  const struct disk_partition *part,
				  u32 progress_base)
{
	ulong blksz = part->blksz ?: desc->blksz;
	ulong chunk_size = ALIGN(RECOVERY_MMC_WRITE_CHUNK, blksz);
	lbaint_t chunk_blocks, cleared = 0;
	u8 *chunk_buf;

	if (chunk_size < blksz)
		chunk_size = blksz;
	chunk_blocks = chunk_size / blksz;

	chunk_buf = memalign(ARCH_DMA_MINALIGN, chunk_size);
	if (!chunk_buf)
		return -ENOMEM;

	memset(chunk_buf, 0, chunk_size);

	while (cleared < part->size) {
		lbaint_t todo = part->size - cleared;
		lbaint_t blk = part->start + cleared;

		if (todo > chunk_blocks)
			todo = chunk_blocks;

		if (!cleared)
			recovery_mmc_begin_erase();
		if (blk_dwrite(desc, blk, todo, chunk_buf) != todo) {
			printf("eMMC zero-fill failed at partition '%s' block "
			       LBAF "\n", spec, blk);
			free(chunk_buf);
			return -EIO;
		}

		cleared += todo;
		recovery_mmc_update_erase_progress(status_leds, progress_base,
						   cleared, part->size);
	}

	free(chunk_buf);
	return 0;
}

static int recovery_mmc_erase_resolved(
	const char *name, struct recovery_status_led_ctrl *status_leds,
	struct blk_desc *desc, const struct disk_partition *part,
	u32 progress_base)
{
	struct mmc *mmc;
	unsigned long long capacity;
	lbaint_t chunk_blocks, erased = 0;
	u32 erase_group;
	ulong blksz;
	bool exact;

	if (!name || !*name || !desc || !part || !part->size)
		return -EINVAL;

	blksz = part->blksz ?: desc->blksz;
	if (!blksz || (unsigned long long)part->size > ~0ULL / blksz)
		return -EOVERFLOW;
	capacity = (unsigned long long)part->size * blksz;
	mmc = find_mmc_device(desc->devnum);
	if (!mmc) {
		printf("Cannot find eMMC device %d for partition '%s'\n",
		       desc->devnum, name);
		return -ENODEV;
	}

	erase_group = mmc->erase_grp_size;
	exact = erase_group &&
		(mmc->can_trim || (!(part->start % erase_group) &&
				   !(part->size % erase_group)));

	recovery_debug_printf("Erasing entire eMMC partition '%s' (%llu blocks, %llu bytes)...\n",
			      name, (unsigned long long)part->size, capacity);

	if (!exact) {
		recovery_debug_printf("eMMC partition '%s' is not erase-group aligned and exact trim is unavailable; zero-filling the complete partition to protect adjacent GPT partitions\n",
				      name);
		return recovery_mmc_zero_part(name, status_leds, desc, part,
					      progress_base);
	}

	chunk_blocks = RECOVERY_MMC_ERASE_CHUNK / blksz;
	if (!chunk_blocks)
		chunk_blocks = 1;
	if (!mmc->can_trim && chunk_blocks < erase_group)
		chunk_blocks = erase_group;
	if (!mmc->can_trim)
		chunk_blocks -= chunk_blocks % erase_group;

	while (erased < part->size) {
		lbaint_t todo = part->size - erased;
		lbaint_t blk = part->start + erased;

		if (todo > chunk_blocks)
			todo = chunk_blocks;
		if (!mmc->can_trim && todo % erase_group)
			todo -= todo % erase_group;
		if (!todo) {
			printf("Cannot safely align eMMC erase for partition '%s'\n",
			       name);
			return -EINVAL;
		}

		if (!erased)
			recovery_mmc_begin_erase();
		if (blk_derase(desc, blk, todo) != todo) {
			printf("eMMC erase failed at partition '%s' block " LBAF
			       " count " LBAF "\n", name, blk, todo);
			return -EIO;
		}

		erased += todo;
		recovery_mmc_update_erase_progress(status_leds, progress_base,
						   erased, part->size);
	}

	return 0;
}

/* Stage the exact POST in free DRAM. No firmware erase in the HTTP callbacks. */
static struct {
	phys_addr_t addr;
	u8 *data;
	size_t total_expected;
	enum recovery_sbe1v1k_layout profile;
	ulong prepared_at;
	bool prepared;
	bool installing;
	char digest[sizeof(boot_sha256)];
	bool validated;
	bool verifying;
} recovery_stream;

static const struct recovery_sbe1v1k_layout_desc *
recovery_sbe1v1k_layout_desc(enum recovery_sbe1v1k_layout layout)
{
	switch (layout) {
	case RECOVERY_SBE1V1K_LAYOUT_MAINLINE:
	case RECOVERY_SBE1V1K_LAYOUT_QWRT:
		return &sbe1v1k_layout_mainline;
	case RECOVERY_SBE1V1K_LAYOUT_EXPANDED:
		return &sbe1v1k_layout_expanded;
	case RECOVERY_SBE1V1K_LAYOUT_LARGE:
		return &sbe1v1k_layout_large;
	default:
		return NULL;
	}
}

static int recovery_verify_sbe1v1k_gpt(
	const struct recovery_sbe1v1k_layout_desc *layout, bool require_hlos_1);
static int recovery_check_sbe1v1k_map(enum recovery_sbe1v1k_layout id);

static void recovery_mmc_stream_reset(void)
{
	if (recovery_stream.data) {
		unmap_sysmem(recovery_stream.data);
		lmb_free(recovery_stream.addr, recovery_stream.total_expected, LMB_NONE);
	}
	memset(&recovery_stream, 0, sizeof(recovery_stream));
}

static int recovery_mmc_stream_prepare(size_t size)
{
	const struct recovery_sbe1v1k_layout_desc *layout =
		recovery_sbe1v1k_layout_desc(active_sbe1v1k_layout);
	int ret;

	if (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_FACTORY) {
		if (!recovery_stream.installing || !boot_sha256[0] ||
		    recovery_check_sbe1v1k_map(active_sbe1v1k_layout))
			return -EPERM;
	} else if (!layout || recovery_verify_sbe1v1k_gpt(layout, true) ||
		   (!recovery_stream.installing && !recovery_boot_ready())) {
		return -EPERM;
	}
	ret = lmb_alloc_mem(LMB_MEM_ALLOC_ANY, ARCH_DMA_MINALIGN,
			    &recovery_stream.addr, size, LMB_NOOVERWRITE);
	if (ret || !recovery_stream.addr)
		return ret ?: -ENOMEM;
	/* The original network loader is still needed for installation. */
	if (boot_sha256[0] && recovery_stream.addr < RECOVERY_SBE1V1K_FIT_TFTP_ADDR + RECOVERY_MAX_UBOOT_SIZE_MMC &&
	    recovery_stream.addr + size > RECOVERY_SBE1V1K_FIT_TFTP_ADDR)
		goto release;
	recovery_stream.data = map_sysmem(recovery_stream.addr, size);
	if (!recovery_stream.data)
		goto release;
	recovery_stream.total_expected = size;
	recovery_stream.prepared_at = get_timer(0);
	recovery_stream.prepared = true;
	prog_write_total = size;
	prog_phase = 4;
	return 0;

release:
	lmb_free(recovery_stream.addr, size, LMB_NONE);
	return -ENOMEM;
}

static bool recovery_control_ok(const u8 *data, size_t len, bool *spectrum)
{
	static const char askey[] = "BOARD=askey_sbe1v1k\n";
	static const char vendor[] = "BOARD=spectrum_sbe1v1k\n";
	static const char dual[] = "SBE1V1K_LAYOUTS=mainline,large\n";
	enum recovery_sbe1v1k_layout profile = recovery_stream.profile;
	char pin[40];
	size_t n;

	*spectrum = len >= sizeof(vendor) - 1 &&
		(!memcmp(data, vendor, sizeof(vendor) - 1) ||
		 !memcmp(data, "BOARD=spectrum,sbe1v1k\n", sizeof(vendor) - 1));
	if (!*spectrum && (profile == RECOVERY_SBE1V1K_LAYOUT_QWRT ||
	    len < sizeof(askey) - 1 || memcmp(data, askey, sizeof(askey) - 1)))
		return false;
	n = *spectrum ? sizeof(vendor) - 1 : sizeof(askey) - 1;
	data += n;
	len -= n;
	/* Untagged Spectrum upgraders write 0:HLOS, never Large's kernel. */
	if (!len)
		return !*spectrum || profile != RECOVERY_SBE1V1K_LAYOUT_LARGE;
	if (!*spectrum && len == sizeof(dual) - 1 && !memcmp(data, dual, len))
		return true;
	/* CONTROL identifies the label-based upgrade writer, not a GPT offset. */
	if (profile == RECOVERY_SBE1V1K_LAYOUT_EXPANDED)
		profile = RECOVERY_SBE1V1K_LAYOUT_MAINLINE;
	n = snprintf(pin, sizeof(pin), "SBE1V1K_LAYOUT=%s\n", recovery_sbe1v1k_layout_name(profile));
	return len == n && n < sizeof(pin) && !memcmp(data, pin, len);
}

/* FWx0 metadata and optional signature: CRC covers all preceding bytes.
 * This checks transport integrity, not publisher authenticity.
 */
static bool recovery_fwtool_ok(const u8 *data, size_t end, size_t tar_end)
{
	size_t stop[2], off = 0;
	u32 crc = 0;
	int i, last;

	if (end < tar_end + 16)
		return false;
	last = data[end - 8] == 0;
	for (i = last; i >= 0; i--) {
		const u8 *trailer;
		u32 size;

		if (end < tar_end + 16)
			return false;
		stop[i] = end - 16;
		trailer = data + stop[i];
		size = get_unaligned_be32(trailer + 12);
		if (memcmp(trailer, "FWx0", 4) ||
		    get_unaligned_be32(trailer + 8) != (i ? 0 : 0x01000000) ||
		    size <= (i ? 16 : 24) || size > 65536 || size > end - tar_end)
			return false;
		end -= size;
	}
	if (end % 512 || get_unaligned_be64(data + end))
		return false;
	for (; tar_end < end; tar_end += 512)
		if (!recovery_tar_header_empty((const void *)(data + tar_end)))
			return false;
	for (i = 0; i <= last; i++) {
		while (off < stop[i]) {
			size_t len = min_t(size_t, stop[i] - off, RECOVERY_MMC_WRITE_CHUNK);

			crc = crc32(crc, data + off, len);
			off += len;
			recovery_watchdog_poll();
			recovery_service_runtime(recovery_runtime_status_leds);
		}
		if (~crc != get_unaligned_be32(data + stop[i] + 4))
			return false;
	}
	return true;
}

struct recovery_payload {
	struct recovery_image_part image;
	struct blk_desc *desc;
	struct disk_partition part;
};

static int recovery_parse_firmware(const struct recovery_sbe1v1k_layout_desc *layout,
				   struct recovery_payload *kernel,
				   struct recovery_payload *rootfs, bool *spectrum)
{
	static const char askey[] = "sysupgrade-askey_sbe1v1k/";
	static const char vendor[] = "sysupgrade-spectrum_sbe1v1k/";
	static const char *const names[] = { "", "CONTROL", "kernel", "root" };
	const u8 *data = recovery_stream.data;
	size_t size = recovery_stream.total_expected, off = 0, len;
	const char *prefix;
	unsigned int seen = 0, i, count = 0;
	bool canonical = true;

	if (size < 512)
		return -EINVAL;
	prefix = !memcmp(data, vendor, sizeof(vendor) - 1) ? vendor : askey;
	while (size - off >= 512) {
		const struct recovery_tar_header *hdr = (const void *)(data + off);
		const char *name = hdr->name + strlen(prefix);

		if (recovery_tar_header_empty(hdr))
			break;
		if (memcmp(hdr->magic, "ustar", 5) || hdr->prefix[0] ||
		    strncmp(hdr->name, prefix, strlen(prefix)) ||
		    recovery_tar_verify_checksum(hdr) ||
		    recovery_tar_octal(hdr->size, sizeof(hdr->size), &len))
			return -EINVAL;
		for (i = 0; i < ARRAY_SIZE(names); i++)
			if (!strncmp(name, names[i], sizeof(hdr->name) - strlen(prefix)))
				break;
		if (i == ARRAY_SIZE(names) || (seen & BIT(i)))
			return -EINVAL;
		seen |= BIT(i);
		if (count++ != i)
			canonical = false;
		off += 512;
		if (!i) {
			if (hdr->typeflag != '5' || len)
				return -EINVAL;
			continue;
		}
		if ((hdr->typeflag && hdr->typeflag != '0') || !len ||
		    len > size - off || ALIGN(len, 512) > size - off)
			return -EINVAL;
		if (i == 1) {
			if (!recovery_control_ok(data + off, len, spectrum))
				return -EINVAL;
		} else {
			struct recovery_payload *p = i == 2 ? kernel : rootfs;

			if (len > (i == 2 ? layout->kernel_size : layout->rootfs_size) * 512ULL)
				return -EFBIG;
			p->image.data = data + off;
			p->image.size = len;
		}
		off += ALIGN(len, 512);
	}
	/* Spectrum archives may omit the directory, put CONTROL last or lack fwtool. */
	if ((seen | BIT(0)) != BIT(ARRAY_SIZE(names)) - 1 ||
	    (!*spectrum && (!canonical || prefix != askey)) || size - off < 1024 ||
	    !recovery_tar_header_empty((const void *)(data + off)) ||
	    !recovery_tar_header_empty((const void *)(data + off + 512)))
		return -EBADMSG;
	off += 1024;
	if (*spectrum && !(size % 512)) {
		while (off < size && recovery_tar_header_empty((const void *)(data + off))) {
			off += 512;
			recovery_watchdog_poll();
		}
		if (off == size)
			return 0;
	}
	return recovery_fwtool_ok(data, size, off) ? 0 : -EBADMSG;
}

/* Compare each block with the verified upload, including the final partial block. */
static int recovery_write_verified(const struct recovery_payload *p, size_t off,
				   size_t count, u8 *buf)
{
	const u8 *src = p->image.data;
	struct blk_desc *desc = p->desc;

	while (count) {
		size_t len = min_t(size_t, count, RECOVERY_MMC_WRITE_CHUNK);
		lbaint_t blocks = DIV_ROUND_UP(len, 512);
		lbaint_t blk = p->part.start + off / 512;

		memcpy(buf, src + off, len);
		memset(buf + len, 0, blocks * 512 - len);
		if (blk_dwrite(desc, blk, blocks, buf) != blocks)
			return -EIO;
		blkcache_invalidate(desc->uclass_id, desc->devnum);
		memset(buf, 0, blocks * 512);
		if (blk_dread(desc, blk, blocks, buf) != blocks || memcmp(buf, src + off, len))
			return -EIO;
		off += len;
		count -= len;
		prog_write_done += len;
		prog_done = prog_erase_done + prog_write_done;
		recovery_watchdog_poll();
		recovery_service_runtime(recovery_runtime_status_leds);
	}
	return 0;
}

static int recovery_flash_firmware(void)
{
	const struct recovery_sbe1v1k_layout_desc *layout =
		recovery_sbe1v1k_layout_desc(recovery_stream.profile);
	struct recovery_status_led_ctrl *leds = recovery_runtime_status_leds;
	struct recovery_payload kernel = {}, rootfs = {};
	struct disk_partition data;
	struct blk_desc *desc;
	u8 *buf;
	bool spectrum = false;
	int ret;

	if (!layout || (recovery_stream.profile == RECOVERY_SBE1V1K_LAYOUT_QWRT && !qwrt_button_unlocked))
		return -EPERM;
	ret = recovery_parse_firmware(layout, &kernel, &rootfs, &spectrum);
	if (ret)
		return ret;
	if (kernel.image.size < 512 || recovery_validate_sbe1v1k_kernel_fit(&kernel.image, spectrum) ||
	    recovery_validate_sbe1v1k_rootfs(&rootfs.image))
		return -ENOEXEC;
	if (recovery_stream.installing && !recovery_stream.validated) {
		recovery_stream.validated = true;
		return 0;
	}
	if (recovery_stream.profile != active_sbe1v1k_layout ||
	    recovery_verify_sbe1v1k_gpt(layout, true) || !recovery_boot_ready() ||
	    recovery_get_mmc_part(layout->kernel_part, &kernel.desc, &kernel.part) ||
	    recovery_get_mmc_part(layout->rootfs_part, &rootfs.desc, &rootfs.part) ||
	    recovery_get_mmc_part(layout->data_part, &desc, &data) ||
	    kernel.desc != desc || rootfs.desc != desc || desc->blksz != 512 ||
	    kernel.image.size > recovery_mmc_part_bytes(&kernel.part) ||
	    rootfs.image.size > recovery_mmc_part_bytes(&rootfs.part))
		return -EPERM;
	buf = memalign(ARCH_DMA_MINALIGN, RECOVERY_MMC_WRITE_CHUNK);
	if (!buf)
		return -ENOMEM;
	prog_write_total = recovery_stream.total_expected;
	prog_erase_total = 3 * RECOVERY_MMC_ERASE_PROGRESS_STEPS;
	prog_total = prog_erase_total + prog_write_total;
	ret = recovery_mmc_erase_resolved(layout->kernel_part, leds, desc, &kernel.part, 0);
	if (!ret)
		ret = recovery_mmc_erase_resolved(layout->rootfs_part, leds, desc, &rootfs.part,
						  RECOVERY_MMC_ERASE_PROGRESS_STEPS);
	if (!ret)
		ret = recovery_mmc_erase_resolved(layout->data_part, leds, desc, &data,
						  2 * RECOVERY_MMC_ERASE_PROGRESS_STEPS);
	if (ret)
		goto out;
	/* Commit the FIT header only after both payloads have passed readback. */
	prog_phase = 2;
	ret = recovery_write_verified(&rootfs, 0, rootfs.image.size, buf);
	if (!ret)
		ret = recovery_write_verified(&kernel, 512, kernel.image.size - 512, buf);
	if (!ret)
		ret = recovery_write_verified(&kernel, 0, 512, buf);
	if (!ret) {
		prog_write_done = prog_write_total;
		prog_done = prog_total;
	}
out:
	free(buf);
	return ret;
}

struct recovery_factory_part {
	const char *name;
	lbaint_t start;
	lbaint_t size;
};

/*
 * The first 25 entries are invariant across the supported factory, mainline,
 * and large layouts.  Do not infer a missing HLOS_1 from labels alone: QSDK
 * code can depend on these numeric partition indices.
 */
static const struct recovery_factory_part sbe1v1k_factory_parts[] = {
	{ "0:SBL1", 34, 2048 },
	{ "0:SBL1_1", 2082, 2048 },
	{ "0:BOOTCONFIG", 4130, 1024 },
	{ "0:BOOTCONFIG1", 5154, 1024 },
	{ "0:QSEE", 6178, 6144 },
	{ "0:QSEE_1", 12322, 6144 },
	{ "0:DEVCFG", 18466, 1024 },
	{ "0:DEVCFG_1", 19490, 1024 },
	{ "0:APDP", 20514, 1024 },
	{ "0:APDP_1", 21538, 1024 },
	{ "0:TME", 22562, 1024 },
	{ "0:TME_1", 23586, 1024 },
	{ "0:RPM", 24610, 1024 },
	{ "0:RPM_1", 25634, 1024 },
	{ "0:CDT", 26658, 1024 },
	{ "0:CDT_1", 27682, 1024 },
	{ "0:APPSBLENV", 28706, 512 },
	{ "0:APPSBL", 29218, 4096 },
	{ "0:APPSBL_1", 33314, 4096 },
	{ "0:ART", 37410, 2048 },
	{ "0:ETHPHYFW", 39458, 1024 },
	{ "0:LICENSE", 40482, 512 },
	{ "0:WIFIFW", 40994, 20480 },
	{ "0:WIFIFW_1", 61474, 20480 },
	{ "0:HLOS", RECOVERY_SBE1V1K_HLOS_START,
	  RECOVERY_SBE1V1K_HLOS_SIZE },
};

struct recovery_sbe1v1k_gpt_part {
	const char *name;
	lbaint_t start;
	lbaint_t size;
	const char *type_guid;
};

/* Factory-compatible Mainline tail. */
static const struct recovery_sbe1v1k_gpt_part sbe1v1k_mainline_tail[] = {
	{ "rootfs", 110626, 249856, "98D2248D-7140-449F-A954-39D67BD6C3B4" },
	{ "rootfs_1", 360482, 249856, "5647B280-DC2A-485D-9913-CF53AC40FA32" },
	{ "rootfs_data", 610338, 1048576, "AB1760DA-A8BB-4D6F-98D2-9AD3AB9009CD" },
	{ "rootfs_data_1", 1658914, 1048576, "1119CEE3-A4F1-43D0-90D1-2D226E401189" },
	{ "econfig", 2707490, 16384, "E0AAF192-CAD4-4128-9F05-D2831CA67B58" },
	{ "edata", 2723874, 32768, "A917AB5A-6C83-48AF-95DB-1004BC925C52" },
	{ "log", 2756642, 262144, "2DD625CE-BC7A-4B6A-933A-57BC0D338E9C" },
	{ "persist", 3018786, 32768, "2F4BBC39-E2DD-4882-87C9-8A402ACE35B2" },
	{ "usr_app", 3051554, 2097152, "BD65288F-D717-4C23-8F2B-EAD6A8A229EB" },
	{ "tls", 5148706, 8192, "2CBA182A-D45E-4F7D-8B40-C8E206AA227A" },
	{ "backup_tls", 5156898, 8192, "1094C6FF-3A45-4BA1-ACC5-F94717881E0F" },
	{ "bypass_cert", 5165090, 4096, "F6B84FE9-4030-44F6-8842-42CF6D6AB37A" },
	{ "rsvd_1", 5169186, 32768, "8ECB9DD2-5907-4D9E-87AF-7EDC799AC7BE" },
	{ "rsvd_2", 5201954, 65536, "5EB110B9-88EF-461F-8867-E601A9E12AC7" },
	{ "rsvd_3", 5267490, 131072, "27E70C71-5403-4CD7-8B7D-D53CBAF9BD89" },
	{ "user_data", 5398562, 9850846, "173F1230-BAB4-4505-8C1C-665E95867EA2" },
	/* Fill to the last usable LBA, leaving room for a valid secondary GPT. */
	{ "ASKEYMFC", 15249408, 0, "D45FCE56-5F25-410E-B914-87CB2C8318F4" },
};

/* Expanded consumes 300 MiB of usr_app capacity. P36..P43 retain
 * their Mainline LBAs. The only 0:HLOS is P28; P25 keeps its OEM bytes. */
static const struct recovery_sbe1v1k_gpt_part sbe1v1k_expanded_tail[] = {
	{ "rootfs", RECOVERY_SBE1V1K_MAINLINE_ROOTFS_START, RECOVERY_SBE1V1K_EXPANDED_ROOTFS_SIZE, "98D2248D-7140-449F-A954-39D67BD6C3B4" },
	{ "0:HLOS", RECOVERY_SBE1V1K_EXPANDED_KERNEL_START, RECOVERY_SBE1V1K_EXPANDED_KERNEL_SIZE, RECOVERY_GPT_TYPE_BASIC_DATA },
	{ "rootfs_data", RECOVERY_SBE1V1K_EXPANDED_DATA_START, RECOVERY_SBE1V1K_EXPANDED_DATA_SIZE, "AB1760DA-A8BB-4D6F-98D2-9AD3AB9009CD" },
	{ 0 }, /* P30 unused */
	{ "econfig", 3321890, 16384, "E0AAF192-CAD4-4128-9F05-D2831CA67B58" },
	{ "edata", 3338274, 32768, "A917AB5A-6C83-48AF-95DB-1004BC925C52" },
	{ "log", 3371042, 262144, "2DD625CE-BC7A-4B6A-933A-57BC0D338E9C" },
	{ "persist", 3633186, 32768, "2F4BBC39-E2DD-4882-87C9-8A402ACE35B2" },
	{ "usr_app", 3665954, 1482752, "BD65288F-D717-4C23-8F2B-EAD6A8A229EB" },
};

static const struct recovery_sbe1v1k_gpt_part *recovery_hlos_tail(bool expanded, unsigned int index)
{
	if (expanded && index < ARRAY_SIZE(sbe1v1k_expanded_tail))
		return &sbe1v1k_expanded_tail[index];
	return &sbe1v1k_mainline_tail[index];
}

static int recovery_appendf(char *buf, size_t size, size_t *offp,
			    const char *fmt, ...)
{
	va_list ap;
	int len;

	if (*offp >= size)
		return -ENOSPC;

	va_start(ap, fmt);
	len = vsnprintf(buf + *offp, size - *offp, fmt, ap);
	va_end(ap);

	if (len < 0)
		return len;
	if (*offp + len >= size)
		return -ENOSPC;

	*offp += len;
	return 0;
}

static int recovery_check_sbe1v1k_prefix(struct blk_desc **descp, bool expanded)
{
	struct blk_desc *desc;
	struct disk_partition part;
	int ret, p;

	ret = blk_get_device_by_str("mmc", recovery_mmcdev(), &desc);
	if (ret < 0)
		return ret;
	ret = blk_dselect_hwpart(desc, EMMC_HWPART_DEFAULT);
	if (ret)
		return ret;
	if (desc->blksz != 512) {
		printf("SBE1V1K GPT requires 512-byte logical blocks, found %lu\n",
		       desc->blksz);
		return -EINVAL;
	}

	/* P1..P26 are mandatory on every installed target. Reject any
	 * additional entry crossing into this prefix in the native view. */
	for (p = 1; p <= MAX_SEARCH_PARTITIONS; p++) {
		ret = part_get_info(desc, p, &part);
		if (p > 26) {
			if (!ret && part.size && part.start < RECOVERY_SBE1V1K_CHAINLOADER_START)
				return -EINVAL;
			continue;
		}
		if (ret)
			return ret;
		if (!part.size || part.start >= RECOVERY_SBE1V1K_CHAINLOADER_START ||
		    part.size > RECOVERY_SBE1V1K_CHAINLOADER_START - part.start)
			return -EINVAL;
		if (p == 26) {
			if (strcmp((const char *)part.name, "0:HLOS_1") ||
			    part.start != RECOVERY_SBE1V1K_HLOS_1_START ||
			    part.size != RECOVERY_SBE1V1K_HLOS_1_SIZE)
				return -EINVAL;
		} else {
			const struct recovery_factory_part *expect = &sbe1v1k_factory_parts[p - 1];
			const char *name = expanded && p == 25 ? RECOVERY_SBE1V1K_ARCHIVE : expect->name;

			if (strcmp((const char *)part.name, name) ||
			    part.start != expect->start || part.size != expect->size)
				return -EINVAL;
		}
	}
	*descp = desc;
	return 0;
}

static const struct recovery_sbe1v1k_gpt_part sbe1v1k_large_tail[] = {
	{ "chainloader", RECOVERY_SBE1V1K_CHAINLOADER_START,
	  RECOVERY_SBE1V1K_CHAINLOADER_SIZE, RECOVERY_GPT_TYPE_BASIC_DATA },
	{ "kernel", RECOVERY_SBE1V1K_KERNEL_START,
	  RECOVERY_SBE1V1K_KERNEL_SIZE, RECOVERY_GPT_TYPE_BASIC_DATA },
	{ "rootfs", RECOVERY_SBE1V1K_ROOTFS_START,
	  RECOVERY_SBE1V1K_ROOTFS_SIZE, RECOVERY_GPT_TYPE_LINUX_FS },
	{ "rootfs_data", RECOVERY_SBE1V1K_DATA_START, 0, RECOVERY_GPT_TYPE_LINUX_FS },
};

static int recovery_partition_count(enum recovery_sbe1v1k_layout id)
{
	switch (id) {
	case RECOVERY_SBE1V1K_LAYOUT_FACTORY:
	case RECOVERY_SBE1V1K_LAYOUT_EXPANDED: /* highest slot, not populated count */
	case RECOVERY_SBE1V1K_LAYOUT_MAINLINE:
	case RECOVERY_SBE1V1K_LAYOUT_QWRT:
		return 26 + ARRAY_SIZE(sbe1v1k_mainline_tail);
	case RECOVERY_SBE1V1K_LAYOUT_LARGE:
		return 26 + ARRAY_SIZE(sbe1v1k_large_tail);
	default:
		return 0;
	}
}

/* YYH FACTORY_PARTITIONS.md: only OEM ASKEYMFC may reach the physical
 * last sector. Never apply this exception to an installed target. */
static bool recovery_valid_end(bool factory, unsigned int number, u64 end, u64 last)
{
	return end <= last || (factory && number == 43 && end == last + 33);
}

/* Share device, bounds and CRC checks, not write-layout policy. */
static int recovery_read_primary_gpt(bool factory, struct blk_desc **device, u8 **snapshot)
{
	unsigned int slots;
	struct blk_desc *desc;
	gpt_header *header;
	u64 last;
	u8 *buf;
	int ret;

	if (!recovery_board_is_sbe1v1k() || strcmp(recovery_mmcdev(), "0"))
		return -EPERM;
	ret = blk_get_device_by_str("mmc", "0", &desc);
	if (ret < 0)
		return ret;
	if (blk_dselect_hwpart(desc, EMMC_HWPART_DEFAULT) ||
	    desc->blksz != 512 || desc->lba <= 67 || desc->lba > 16777216)
		return -EINVAL;
	last = desc->lba - 34;
	buf = memalign(ARCH_DMA_MINALIGN, 34 * 512);
	if (!buf)
		return -ENOMEM;
	ret = -EIO;
	blkcache_invalidate(desc->uclass_id, desc->devnum);
	if (blk_dread(desc, 0, 34, buf) != 34)
		goto out;
	header = (gpt_header *)(buf + 512);
	ret = -EINVAL;
	/* Bound the actual CRC span. OEM GPTs may reserve fewer slots than
	 * the 128 we generate. Never parse entries outside that span. */
	slots = le32_to_cpu(header->num_partition_entries);
	if (le64_to_cpu(header->my_lba) != 1 ||
	    le32_to_cpu(header->header_size) != sizeof(*header) ||
	    le64_to_cpu(header->partition_entry_lba) != 2 ||
	    !slots || slots > 128 ||
	    le32_to_cpu(header->sizeof_partition_entry) != sizeof(gpt_entry) ||
	    le64_to_cpu(header->first_usable_lba) != 34 ||
	    (!factory && (le64_to_cpu(header->last_usable_lba) != last ||
			 le64_to_cpu(header->alternate_lba) != desc->lba - 1)) ||
	    le64_to_cpu(header->last_usable_lba) < 34 ||
	    le64_to_cpu(header->last_usable_lba) >= desc->lba ||
	    is_valid_gpt_buf(desc, buf))
		goto out;
	*device = desc;
	*snapshot = buf;
	return 0;
out:
	free(buf);
	return ret;
}

/* Only OEM may omit HLOS_1. Expanded leaves slot 30 empty, not an LBA gap. */
static int recovery_read_sbe1v1k_map(enum recovery_sbe1v1k_layout id,
				     struct blk_desc **device, u8 **snapshot,
				     bool probe)
{
	static const efi_guid_t unused = { 0 };
	bool large = id == RECOVERY_SBE1V1K_LAYOUT_LARGE;
	bool expanded = id == RECOVERY_SBE1V1K_LAYOUT_EXPANDED;
	bool factory = id == RECOVERY_SBE1V1K_LAYOUT_FACTORY;
	bool gap = false, compact = false;
	unsigned int count = recovery_partition_count(id), slots;
	struct blk_desc *desc;
	gpt_header *header;
	gpt_entry *entries;
	u64 next = 34, last;
	unsigned int i, j;
	u8 *buf;
	int ret;

	if (!count)
		return -EPERM;
	ret = recovery_read_primary_gpt(factory, &desc, &buf);
	if (ret)
		return ret;
	last = desc->lba - 34;
	header = (gpt_header *)(buf + 512);
	entries = (gpt_entry *)(buf + 1024);
	slots = le32_to_cpu(header->num_partition_entries);
	ret = -EINVAL;

	for (i = 0; i < slots; i++) {
		const gpt_entry *entry = &entries[i];
		bool empty = !memcmp(&entry->partition_type_guid, &unused,
				     sizeof(unused));
		u64 start = le64_to_cpu(entry->starting_lba);
		u64 end = le64_to_cpu(entry->ending_lba);
		const char *name;
		u64 lba, blocks;
		unsigned int slot = i + compact;

		if (factory && i == 25 && (empty || start == RECOVERY_SBE1V1K_CHAINLOADER_START)) {
			if (next != RECOVERY_SBE1V1K_HLOS_1_START)
				goto out;
			gap = true;
			next = RECOVERY_SBE1V1K_CHAINLOADER_START;
			if (empty)
				continue;
			compact = true;
			slot++;
		}
		/* Expanded omits p30 without renumbering p31..p43. */
		if (expanded && slot == 29) {
			if (memchr_inv(entry, 0, sizeof(*entry)))
				goto out;
			continue;
		}
		if (slot >= count) {
			if (!empty) /* includes stale p40 after Large p30 */
				goto out;
			continue;
		}
		if (empty || start != next || end < start ||
		    !recovery_valid_end(factory, slot + 1, end, last))
			goto out;
		if (i < ARRAY_SIZE(sbe1v1k_factory_parts)) {
			name = expanded && i == 24 ? RECOVERY_SBE1V1K_ARCHIVE :
				sbe1v1k_factory_parts[i].name;
			lba = sbe1v1k_factory_parts[i].start;
			blocks = sbe1v1k_factory_parts[i].size;
		} else if (slot == 25) {
			name = "0:HLOS_1";
			lba = RECOVERY_SBE1V1K_HLOS_1_START;
			blocks = RECOVERY_SBE1V1K_HLOS_1_SIZE;
		} else if (large) {
			name = sbe1v1k_large_tail[i - 26].name;
			lba = sbe1v1k_large_tail[i - 26].start;
			blocks = sbe1v1k_large_tail[i - 26].size;
		} else {
			const struct recovery_sbe1v1k_gpt_part *part =
				recovery_hlos_tail(expanded, slot - 26);

			name = part->name;
			lba = part->start;
			blocks = part->size;
		}
		if (start != lba || (blocks && end - start + 1 != blocks) ||
		    (!blocks && large && (end != last || end - start + 1 < 1048576)))
			goto out;
		for (j = 0; j < ARRAY_SIZE(entry->partition_name); j++) {
			if (le16_to_cpu(entry->partition_name[j]) != name[j])
				goto out;
			if (!name[j])
				break;
		}
		next = end + 1;
	}
	if (slots + compact < count || (expanded && next != last + 1))
		goto out;
	if (factory) {
		u8 digest[SHA256_SUM_LEN];
		sha256_context sha;

		if ((!gap && next != desc->lba) ||
		    (le64_to_cpu(header->last_usable_lba) != last && next != desc->lba) ||
		    last < sbe1v1k_mainline_tail[ARRAY_SIZE(sbe1v1k_mainline_tail) - 1].start)
			goto out;
		sha256_starts(&sha);
		sha256_update(&sha, buf + 512, 33 * 512);
		sha256_finish(&sha, digest);
		if (probe) {
			memcpy(factory_digest, digest, sizeof(digest));
			factory_gap = gap;
			factory_compact = compact;
		} else if (memcmp(factory_digest, digest, sizeof(digest))) {
			goto out;
		}
	}
	*device = desc;
	*snapshot = buf;
	return 0;
out:
	free(buf);
	return ret;
}

static int recovery_check_sbe1v1k_map(enum recovery_sbe1v1k_layout id)
{
	struct blk_desc *desc;
	u8 *buf = NULL;
	int ret;

	if (!recovery_board_is_sbe1v1k())
		return 0;
	ret = recovery_read_sbe1v1k_map(id, &desc, &buf, false);
	free(buf);
	return ret;
}

/* The validated primary GPT proves that the entire destination is free.
 * Reuse the 33-sector verification buffer before publishing either GPT. */
static int recovery_copy_factory_slot(struct blk_desc *desc, u8 *buf)
{
	u8 *check = buf + 16 * 512;
	lbaint_t off;

	for (off = 0; off < RECOVERY_SBE1V1K_HLOS_SIZE; off += 16) {
		lbaint_t src = RECOVERY_SBE1V1K_HLOS_START + off;
		lbaint_t dst = RECOVERY_SBE1V1K_HLOS_1_START + off;

		if (blk_dread(desc, src, 16, buf) != 16)
			return -EIO;
		storage_touched = true;
		if (blk_dwrite(desc, dst, 16, buf) != 16)
			return -EIO;
		blkcache_invalidate(desc->uclass_id, desc->devnum);
		if (blk_dread(desc, dst, 16, check) != 16 || memcmp(buf, check, 16 * 512))
			return -EIO;
		recovery_watchdog_poll();
	}
	return 0;
}

static int recovery_invalidate_fit(struct blk_desc *desc, u64 start, u8 *verify)
{
	storage_touched = true;
	memset(verify, 0, 512);
	if (blk_dwrite(desc, start, 1, verify) != 1)
		return -EIO;
	blkcache_invalidate(desc->uclass_id, desc->devnum);
	memset(verify + 512, 0xff, 512);
	if (blk_dread(desc, start, 1, verify + 512) != 1 ||
	    memcmp(verify, verify + 512, 512))
		return -EIO;
	return 0;
}

/* Preserve prefix GUIDs and extents. Only the P25 label changes for Expanded. */
static int recovery_write_sbe1v1k_gpt(const struct recovery_sbe1v1k_layout_desc *layout,
				      const struct recovery_sbe1v1k_layout_desc *source)
{
	bool large = layout->id == RECOVERY_SBE1V1K_LAYOUT_LARGE;
	bool expanded = layout->id == RECOVERY_SBE1V1K_LAYOUT_EXPANDED;
	bool fill = active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_FACTORY && factory_gap;
	const struct recovery_sbe1v1k_gpt_part *tail = large ?
		sbe1v1k_large_tail : sbe1v1k_mainline_tail;
	size_t count = large ? ARRAY_SIZE(sbe1v1k_large_tail) : ARRAY_SIZE(sbe1v1k_mainline_tail);
	struct blk_desc *desc;
	gpt_header *header;
	gpt_entry *entries;
	u8 *buf, *verify = NULL;
	u64 next = RECOVERY_SBE1V1K_CHAINLOADER_START;
	unsigned int i, j;
	int ret;

	ret = recovery_read_sbe1v1k_map(active_sbe1v1k_layout, &desc, &buf, false);
	if (ret)
		return ret;
	header = (gpt_header *)(buf + 512);
	entries = (gpt_entry *)(buf + 1024);
	ret = -ENOSPC;
	if (desc->lba - 34 < tail[count - 1].start + (large ? 1048575 : 0))
		goto out;
	/* Normalize the destination, never inherit the OEM backup location. */
	header->num_partition_entries = cpu_to_le32(128);
	header->alternate_lba = cpu_to_le64(desc->lba - 1);
	header->last_usable_lba = cpu_to_le64(desc->lba - 34);
	memset(entries + (fill ? 25 : 26), 0, (128 - (fill ? 25 : 26)) * sizeof(*entries));
	ret = -EINVAL;
	if (fill) {
		gpt_entry *slot = &entries[25];
		char uuid[UUID_STR_LEN + 1];

		slot->starting_lba = cpu_to_le64(RECOVERY_SBE1V1K_HLOS_1_START);
		slot->ending_lba = cpu_to_le64(RECOVERY_SBE1V1K_CHAINLOADER_START - 1);
		gen_rand_uuid_str(uuid, UUID_STR_FORMAT_STD);
		if (uuid_str_to_bin(uuid, slot->unique_partition_guid.b, UUID_STR_FORMAT_GUID) ||
		    uuid_str_to_bin(RECOVERY_SBE1V1K_HLOS_1_TYPE_GUID,
				    slot->partition_type_guid.b, UUID_STR_FORMAT_GUID))
			goto out;
		for (j = 0; j < sizeof("0:HLOS_1") - 1; j++)
			slot->partition_name[j] = cpu_to_le16("0:HLOS_1"[j]);
	}
	if (expanded || active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_EXPANDED) {
		const char *name = expanded ? RECOVERY_SBE1V1K_ARCHIVE : "0:HLOS";

		memset(entries[24].partition_name, 0, sizeof(entries[24].partition_name));
		for (j = 0; name[j]; j++)
			entries[24].partition_name[j] = cpu_to_le16(name[j]);
	}
	for (i = 0; i < count; i++) {
		const struct recovery_sbe1v1k_gpt_part *part = large ? &tail[i] :
			recovery_hlos_tail(expanded, i);
		gpt_entry *entry = &entries[26 + i];
		char uuid[UUID_STR_LEN + 1];

		/* entries[29] stays zero. The first sector of p31 still follows p29. */
		if (expanded && i + 27 == 30)
			continue;
		if (part->start != next || strlen(part->name) >= ARRAY_SIZE(entry->partition_name))
			goto out;
		next = part->size ? next + part->size : desc->lba - 33;
		entry->starting_lba = cpu_to_le64(part->start);
		entry->ending_lba = cpu_to_le64(next - 1);
		gen_rand_uuid_str(uuid, UUID_STR_FORMAT_STD);
		if (uuid_str_to_bin(uuid, entry->unique_partition_guid.b, UUID_STR_FORMAT_GUID) ||
		    uuid_str_to_bin(part->type_guid, entry->partition_type_guid.b, UUID_STR_FORMAT_GUID))
			goto out;
		for (j = 0; part->name[j]; j++)
			entry->partition_name[j] = cpu_to_le16(part->name[j]);
	}

	verify = memalign(ARCH_DMA_MINALIGN, 33 * 512);
	if (!verify) {
		ret = -ENOMEM;
		goto out;
	}
	if (fill) {
		ret = recovery_copy_factory_slot(desc, verify);
		if (ret)
			goto out;
	}
	/* The new P28 starts inside Large's live rootfs. Disable the old
	 * kernel first so an interruption cannot boot that rootfs mid-write. */
	if (expanded && active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_LARGE) {
		ret = recovery_invalidate_fit(desc, RECOVERY_SBE1V1K_KERNEL_START, verify);
		if (ret)
			goto out;
	}
	/* Mainline/QWRT -> Expanded was checked read-only before P40. */
	if (expanded ? source != &sbe1v1k_layout_mainline :
	    !large && active_sbe1v1k_layout != RECOVERY_SBE1V1K_LAYOUT_FACTORY) {
		ret = recovery_invalidate_fit(desc, layout->kernel_start, verify);
		if (ret)
			goto out;
	}
	/* Native writer computes both CRCs and leaves the backup header in memory. */
	header->header_crc32 = 0;
	storage_touched = true;
	ret = write_gpt_table(desc, header, entries);
	blkcache_invalidate(desc->uclass_id, desc->devnum);
	if (ret)
		goto out;
	ret = -EIO;
	if (blk_dread(desc, desc->lba - 33, 33, verify) != 33 ||
	    memcmp(verify, entries, 32 * 512) || memcmp(verify + 32 * 512, header, 512) ||
	    blk_dread(desc, 2, 32, verify) != 32 || memcmp(verify, entries, 32 * 512))
		goto out;
	part_init(desc);
	ret = 0;
out:
	free(verify);
	free(buf);
	return ret;
}

/* After exact primary-map validation, cross-check U-Boot's native view
 * by slot. Discovery below still uses the original label-based probes. */
static int recovery_check_slot(struct blk_desc *desc, int number, const char *spec,
			       lbaint_t start, lbaint_t size)
{
	struct disk_partition part;
	int ret = part_get_info(desc, number, &part);

	if (ret || strncmp(spec, "0#", 2) || strcmp((const char *)part.name, spec + 2) ||
	    part.start != start || (size ? part.size != size : part.size < 1048576))
		return ret ?: -EINVAL;
	return 0;
}

static int recovery_verify_sbe1v1k_gpt(
	const struct recovery_sbe1v1k_layout_desc *layout,
	bool require_hlos_1)
{
	struct disk_partition part;
	struct blk_desc *desc;
	bool expanded = layout->id == RECOVERY_SBE1V1K_LAYOUT_EXPANDED;
	bool large = layout->id == RECOVERY_SBE1V1K_LAYOUT_LARGE;
	int ret;

	if (require_hlos_1) {
		ret = recovery_check_sbe1v1k_map(layout->id);
		if (ret)
			return ret;
		ret = recovery_check_sbe1v1k_prefix(&desc, expanded);
		if (ret)
			return ret;
		ret = recovery_check_slot(desc, large ? 27 : 40, layout->uboot_part,
					  layout->uboot_start, layout->uboot_size);
		if (ret)
			return ret;
		ret = recovery_check_slot(desc, large || expanded ? 28 : 25, layout->kernel_part,
					  layout->kernel_start, layout->kernel_size);
		if (ret)
			return ret;
		ret = recovery_check_slot(desc, large ? 29 : 27, layout->rootfs_part,
					  layout->rootfs_start, layout->rootfs_size);
		if (ret)
			return ret;
		return recovery_check_slot(desc, large ? 30 : 29, layout->data_part,
					   layout->data_start, layout->data_size);
	}

	ret = recovery_get_mmc_part_ex(expanded ? "0#" RECOVERY_SBE1V1K_ARCHIVE : "0#0:HLOS",
				       &desc, &part, true);
	if (ret || part.start != RECOVERY_SBE1V1K_HLOS_START ||
	    part.size != RECOVERY_SBE1V1K_HLOS_SIZE)
		return ret ?: -EINVAL;
	if (!large) {
		ret = recovery_get_mmc_part_ex("0#0:HLOS_1", &desc, &part,
						   true);
		if (ret || part.start != RECOVERY_SBE1V1K_HLOS_1_START ||
		    part.size != RECOVERY_SBE1V1K_HLOS_1_SIZE)
			return ret ?: -EINVAL;
		ret = part_get_info(desc, 27, &part);
		if (ret || strcmp((const char *)part.name, "rootfs"))
			return ret ?: -EINVAL;
	}

	ret = recovery_get_mmc_part_ex(layout->uboot_part, &desc, &part,
					    true);
	if (ret || part.start != layout->uboot_start ||
	    part.size != layout->uboot_size)
		return ret ?: -EINVAL;

	ret = recovery_get_mmc_part_ex(layout->kernel_part, &desc, &part,
					    true);
	if (ret || part.start != layout->kernel_start ||
	    part.size != layout->kernel_size)
		return ret ?: -EINVAL;

	ret = recovery_get_mmc_part_ex(layout->rootfs_part, &desc, &part,
					    true);
	if (ret || part.start != layout->rootfs_start ||
	    part.size != layout->rootfs_size)
		return ret ?: -EINVAL;

	ret = recovery_get_mmc_part_ex(layout->data_part, &desc, &part,
					    true);
	if (ret || part.start != layout->data_start ||
	    (layout->data_size ? part.size != layout->data_size :
	     part.size < 1048576))
		return ret ?: -EINVAL;

	return 0;
}

static int recovery_apply_sbe1v1k_layout(enum recovery_sbe1v1k_layout profile)
{
	const struct recovery_sbe1v1k_layout_desc *layout = recovery_sbe1v1k_layout_desc(profile);
	char bootargs[128];
	int ret;

	if (!layout)
		return -EINVAL;

	if (snprintf(bootargs, sizeof(bootargs),
		     "console=ttyMSM0,115200n8 rootwait root=%s",
		     layout->rootarg) >= sizeof(bootargs))
		return -ENOSPC;

	ret = env_set("kernpart", layout->kernpart);
	ret = ret ?: env_set("rootpart", layout->rootarg);
	ret = ret ?: env_set("bootargs", bootargs);
	if (ret)
		return ret;

	active_sbe1v1k_layout = profile;
	recovery_debug_printf("SBE1V1K partition profile: %s\n", recovery_sbe1v1k_layout_name(profile));
	return 0;
}

static int recovery_detect_sbe1v1k_layout(void)
{
	struct blk_desc *desc;
	u8 *buf;

	active_sbe1v1k_layout = RECOVERY_SBE1V1K_LAYOUT_UNKNOWN;
	/* Identify geometry independently of writable boot settings. The OEM
	 * tail shares Mainline anchors but must migrate before direct writes. */
	if (!recovery_verify_sbe1v1k_gpt(&sbe1v1k_layout_large, false))
		return recovery_apply_sbe1v1k_layout(RECOVERY_SBE1V1K_LAYOUT_LARGE);
	if (!recovery_read_sbe1v1k_map(RECOVERY_SBE1V1K_LAYOUT_FACTORY,
				       &desc, &buf, true)) {
		free(buf);
		active_sbe1v1k_layout = RECOVERY_SBE1V1K_LAYOUT_FACTORY;
		return 0;
	}
	if (!recovery_verify_sbe1v1k_gpt(&sbe1v1k_layout_expanded, false))
		return recovery_apply_sbe1v1k_layout(RECOVERY_SBE1V1K_LAYOUT_EXPANDED);
	if (!recovery_verify_sbe1v1k_gpt(&sbe1v1k_layout_mainline, false))
		return recovery_apply_sbe1v1k_layout(RECOVERY_SBE1V1K_LAYOUT_MAINLINE);
	printf("SBE1V1K partition profile is unknown; writes disabled\n");
	return -ENOENT;
}

static bool recovery_fit_string(const void *fit, int node, const char *key,
				const char *expected)
{
	int len;
	const char *value = fdt_getprop(fit, node, key, &len);

	return value && len == (int)strlen(expected) + 1 && !memcmp(value, expected, len);
}

static bool recovery_fit_component(const void *fit, const char *path,
				   const char *type, u32 address)
{
	int node = fdt_path_offset(fit, path);
	int hash, len;
	const fdt32_t *cell;

	if (node < 0 || !recovery_fit_string(fit, node, "type", type) ||
	    !recovery_fit_string(fit, node, "arch", "arm64") ||
	    !recovery_fit_string(fit, node, "compression", "none"))
		return false;
	hash = fdt_subnode_offset(fit, node, "hash-1");
	if (hash < 0 || !recovery_fit_string(fit, hash, "algo", "sha1") ||
	    fdt_getprop(fit, hash, "ignore", NULL) ||
	    !fdt_getprop(fit, hash, "value", &len) || len != 20)
		return false;
	if (!address)
		return true;
	cell = fdt_getprop(fit, node, "load", &len);
	if (!cell || len != sizeof(*cell) || fdt32_to_cpu(*cell) != address)
		return false;
	cell = fdt_getprop(fit, node, "entry", &len);
	return cell && len == sizeof(*cell) && fdt32_to_cpu(*cell) == address;
}

static bool recovery_is_sbe1v1k_chainloader_fit(const void *fit,
						size_t fit_size)
{
	int configs, conf, kernel;

	if (fit_check_format(fit, fit_size))
		return false;

	/* bootm follows the default configuration, not the image list. Match
	 * the stock shim contract checked by uboot/build.sh, including the DTB. */
	configs = fdt_path_offset(fit, "/configurations");
	conf = fdt_path_offset(fit, "/configurations/conf-1");
	kernel = fdt_path_offset(fit, "/images/kernel-1");
	return configs >= 0 && conf >= 0 && kernel >= 0 &&
	       recovery_fit_string(fit, 0, FIT_DESC_PROP,
				   "SBE1V1K stock-bootm compatible chainloader FIT") &&
	       recovery_fit_string(fit, configs, "default", "conf-1") &&
	       recovery_fit_string(fit, conf, "kernel", "kernel-1") &&
	       recovery_fit_string(fit, conf, "fdt", "fdt-1") &&
	       recovery_fit_string(fit, kernel, "os", "linux") &&
	       recovery_fit_component(fit, "/images/kernel-1", "kernel", 0x4a188000) &&
	       recovery_fit_component(fit, "/images/fdt-1", "flat_dt", 0) &&
	       recovery_fit_component(fit, "/images/uboot-1", "firmware", 0x4a240000);
}

static bool recovery_ram_range_ok(ulong addr, size_t size)
{
	ulong ram_start = (ulong)gd->ram_base;
	ulong ram_size = (ulong)gd->ram_size;
	ulong ram_end;

	if (!ram_size || addr < ram_start)
		return false;
	if (ram_size > ULONG_MAX - ram_start)
		return false;
	ram_end = ram_start + ram_size;

	return addr <= ram_end && size <= ram_end - addr;
}

/* After a GPT switch the previous slot may no longer have a name. Read only
 * a compiled-in loader range on the already selected eMMC user area. */
static int recovery_read_loader_at(struct blk_desc *desc,
				   const struct recovery_sbe1v1k_layout_desc *layout,
				   void **fitp, size_t *fit_sizep)
{
	const char *uboot_part = layout->uboot_part;
	const ulong blksz = 512;
	unsigned long max = recovery_uboot_limit();
	lbaint_t blocks;
	size_t fit_size;
	size_t read_size;
	u8 *header = NULL;
	u8 *fit = NULL;
	int ret;

	if (desc->blksz != 512 || layout->uboot_start > desc->lba ||
	    layout->uboot_size > desc->lba - layout->uboot_start)
		return -EINVAL;
	blkcache_invalidate(desc->uclass_id, desc->devnum);
	header = memalign(ARCH_DMA_MINALIGN, blksz);
	if (!header)
		return -ENOMEM;
	if (blk_dread(desc, layout->uboot_start, 1, header) != 1) {
		printf("Failed to read chainloader FIT header from '%s'\n",
		       uboot_part);
		ret = -EIO;
		goto out;
	}
	if (fdt_check_header(header)) {
		ret = -ENOEXEC;
		goto out;
	}

	fit_size = fit_get_size(header);
	if (fit_size < sizeof(struct fdt_header) || fit_size > max ||
	    fit_size > RECOVERY_MAX_UBOOT_SIZE_MMC || fit_size > layout->uboot_size * blksz) {
		printf("Installed chainloader FIT size %lu is invalid for '%s'\n",
		       (ulong)fit_size, uboot_part);
		ret = -EFBIG;
		goto out;
	}

	blocks = (fit_size + blksz - 1) / blksz;
	read_size = blocks * blksz;
	fit = memalign(ARCH_DMA_MINALIGN, read_size);
	if (!fit) {
		ret = -ENOMEM;
		goto out;
	}
	if (blk_dread(desc, layout->uboot_start, blocks, fit) != blocks) {
		printf("Failed to read chainloader FIT from '%s'\n",
		       uboot_part);
		ret = -EIO;
		goto out;
	}
	/* Callers validate the complete FIT before using it as boot evidence. */
	*fitp = fit;
	*fit_sizep = fit_size;
	fit = NULL;
	ret = 0;
	recovery_debug_printf("Preserved installed SBE1V1K chainloader FIT from '%s' (%lu bytes)\n",
			      uboot_part, (ulong)fit_size);

out:
	free(fit);
	free(header);
	return ret;
}

static int recovery_read_installed_chainloader_fit(
	const struct recovery_sbe1v1k_layout_desc *layout, void **fitp, size_t *fit_sizep)
{
	struct disk_partition part;
	struct blk_desc *desc;
	int ret = recovery_get_mmc_part(layout->uboot_part, &desc, &part);

	if (ret || part.start != layout->uboot_start || part.size != layout->uboot_size)
		return ret ?: -EINVAL;
	return recovery_read_loader_at(desc, layout, fitp, fit_sizep);
}

static int recovery_validate_chainloader_fit(const void *fit, size_t fit_size)
{
	int ret;

	if (!fit || fit_size < sizeof(struct fdt_header) ||
	    fit_size > RECOVERY_MAX_UBOOT_SIZE_MMC ||
	    fit_size > recovery_uboot_limit())
		return -EINVAL;
	ret = recovery_verify_fit_payload(fit, fit_size);
	if (ret)
		return ret;
	return recovery_is_sbe1v1k_chainloader_fit(fit, fit_size) ? 0 : -ENOEXEC;
}

static u8 *recovery_alloc_loader_buffer(size_t size)
{
	return memalign(ARCH_DMA_MINALIGN, ALIGN(size, 512));
}

static int
recovery_install_chainloader_fit(const struct recovery_sbe1v1k_layout_desc *layout,
				 struct recovery_status_led_ctrl *status_leds,
				 const void *fit, size_t fit_size, u8 *readback)
{
	struct disk_partition part;
	struct blk_desc *desc;
	ulong blksz;
	size_t read_size;
	lbaint_t blocks;
	int ret;

	if (!layout)
		return -EINVAL;
	ret = recovery_validate_chainloader_fit(fit, fit_size);
	if (ret)
		return ret;

	ret = recovery_get_mmc_part(layout->uboot_part, &desc, &part);
	if (ret)
		return ret;
	blksz = part.blksz ?: desc->blksz;
	if (desc->blksz != 512 || blksz != 512 ||
	    part.start != layout->uboot_start ||
	    part.size != layout->uboot_size)
		return -EINVAL;
	if (fit_size > recovery_mmc_part_bytes(&part))
		return -EFBIG;
	read_size = ALIGN(fit_size, blksz);
	blocks = read_size / blksz;
	memcpy(readback, fit, fit_size);
	memset(readback + fit_size, 0, read_size - fit_size);
	ret = recovery_mmc_erase_resolved(layout->uboot_part, status_leds, desc, &part, 0);
	if (ret)
		return ret;
	prog_phase = 2;
	if (blk_dwrite(desc, part.start, blocks, readback) != blocks)
		return -EIO;
	prog_write_done = fit_size;
	prog_done = prog_erase_done + prog_write_done;
	recovery_service_runtime(status_leds);
	memset(readback, 0, read_size);
	if (blk_dread(desc, part.start, blocks, readback) != blocks) {
		printf("Failed to read back chainloader FIT from '%s'\n",
		       layout->uboot_part);
		return -EIO;
	}
	if (memcmp(readback, fit, fit_size)) {
		printf("Chainloader FIT readback mismatch in '%s'\n",
		       layout->uboot_part);
		return -EIO;
	}
	ret = recovery_validate_chainloader_fit(readback, fit_size);
	if (ret)
		return ret;
	recovery_service_runtime(status_leds);
	recovery_debug_printf("Chainloader FIT write and full readback verified in '%s'\n",
			      layout->uboot_part);
	return 0;
}

static int recovery_load_appsblenv(u8 **bufp, size_t *env_bytesp,
				   struct blk_desc **descp,
				   struct disk_partition *partp)
{
	struct disk_partition part;
	struct blk_desc *desc;
	unsigned long long capacity;
	u8 *buf;
	int ret;

	/* APPSBLENV is always in the eMMC user area.  A previous backup or
	 * restore request may have left the block device on boot0/boot1. */
	ret = blk_get_device_by_str("mmc", recovery_mmcdev(), &desc);
	if (ret < 0)
		return ret;
	ret = blk_dselect_hwpart(desc, EMMC_HWPART_DEFAULT);
	if (ret)
		return ret;

	ret = recovery_get_mmc_part(RECOVERY_APPSBLENV_PART, &desc, &part);
	if (ret)
		return ret;

	capacity = recovery_mmc_part_bytes(&part);
	if (capacity != RECOVERY_APPSBLENV_SIZE) {
		printf("Unexpected APPSBLENV size %llu, expected %lu\n",
		       capacity, RECOVERY_APPSBLENV_SIZE);
		return -EINVAL;
	}

	buf = memalign(ARCH_DMA_MINALIGN, RECOVERY_APPSBLENV_SIZE);
	if (!buf)
		return -ENOMEM;

	if (blk_dread(desc, part.start, part.size, buf) != part.size) {
		printf("Failed to read APPSBLENV from eMMC\n");
		free(buf);
		return -EIO;
	}

	*bufp = buf;
	*env_bytesp = RECOVERY_APPSBLENV_SIZE;
	if (descp)
		*descp = desc;
	if (partp)
		*partp = part;

	return 0;
}

static int recovery_verify_appsblenv_crc(const u8 *env_buf, size_t env_bytes)
{
	u32 stored_crc;
	u32 calc_crc;

	if (env_bytes <= RECOVERY_ENV_CRC_SIZE)
		return -EINVAL;

	memcpy(&stored_crc, env_buf, sizeof(stored_crc));
	calc_crc = crc32(0, env_buf + RECOVERY_ENV_CRC_SIZE,
			 env_bytes - RECOVERY_ENV_CRC_SIZE);
	if (stored_crc != calc_crc) {
		printf("APPSBLENV CRC mismatch: stored 0x%08x calculated 0x%08x\n",
		       stored_crc, calc_crc);
		return -EBADMSG;
	}

	return 0;
}

struct recovery_env_update {
	const char *key;
	const char *value;
};

static bool recovery_env_entry_is_key(const char *entry, const char *key)
{
	size_t key_len = strlen(key);

	return !strncmp(entry, key, key_len) && entry[key_len] == '=';
}

static bool recovery_env_entry_replaced(const char *entry,
					const struct recovery_env_update *updates,
					size_t update_count)
{
	size_t i;

	for (i = 0; i < update_count; i++) {
		if (recovery_env_entry_is_key(entry, updates[i].key))
			return true;
	}

	return false;
}

static int recovery_env_append(char *data, size_t data_size, size_t *offp,
			       const char *key, const char *value)
{
	int len;

	if (*offp >= data_size)
		return -ENOSPC;

	len = snprintf(data + *offp, data_size - *offp, "%s=%s", key, value);
	if (len < 0)
		return len;

	if (*offp + len + 2 > data_size)
		return -ENOSPC;

	*offp += len + 1;
	return 0;
}

static int recovery_update_env_data(u8 *env_data, size_t data_size,
				    const struct recovery_env_update *updates,
				    size_t update_count)
{
	char *new_data;
	size_t old_off = 0;
	size_t new_off = 0;
	size_t i;
	int ret = 0;

	new_data = malloc(data_size);
	if (!new_data)
		return -ENOMEM;
	memset(new_data, 0, data_size);

	while (old_off < data_size && env_data[old_off]) {
		const char *entry = (const char *)env_data + old_off;
		size_t remain = data_size - old_off;
		size_t entry_len = strnlen(entry, remain);

		if (entry_len == remain) {
			ret = -EINVAL;
			goto out;
		}

		if (!recovery_env_entry_replaced(entry, updates, update_count)) {
			if (new_off + entry_len + 2 > data_size) {
				ret = -ENOSPC;
				goto out;
			}
			memcpy(new_data + new_off, entry, entry_len + 1);
			new_off += entry_len + 1;
		}

		old_off += entry_len + 1;
	}

	for (i = 0; i < update_count; i++) {
		ret = recovery_env_append(new_data, data_size, &new_off,
						  updates[i].key, updates[i].value);
		if (ret)
			goto out;
	}

	memcpy(env_data, new_data, data_size);

out:
	free(new_data);
	return ret;
}

static const char *recovery_env_find_value(const u8 *env_data,
						   size_t data_size,
						   const char *key)
{
	size_t off = 0;

	while (off < data_size && env_data[off]) {
		const char *entry = (const char *)env_data + off;
		size_t remain = data_size - off;
		size_t entry_len = strnlen(entry, remain);

		if (entry_len == remain)
			return NULL;

		if (recovery_env_entry_is_key(entry, key))
			return entry + strlen(key) + 1;

		off += entry_len + 1;
	}

	return NULL;
}


static int recovery_verify_env_updates(const u8 *env_data, size_t data_size,
				       const struct recovery_env_update *updates,
				       size_t update_count)
{
	const char *value;
	size_t i;

	for (i = 0; i < update_count; i++) {
		value = recovery_env_find_value(env_data, data_size,
					updates[i].key);
		if (!value) {
			printf("APPSBLENV missing '%s' after write\n",
			       updates[i].key);
			return -EINVAL;
		}

		if (strcmp(value, updates[i].value)) {
			printf("APPSBLENV mismatch for '%s' after write\n",
			       updates[i].key);
			return -EINVAL;
		}
	}

	return 0;
}

/* Build the same six fields for verification and installation. Only an
 * existing installation may use YYH's original unguarded read command. */
enum recovery_env_action { ENV_PROBE, ENV_CHECK_BOOT, ENV_PREFLIGHT_BOOT, ENV_WRITE_BOOT, ENV_READBACK };

static int recovery_boot_env(enum recovery_sbe1v1k_layout profile,
			     u8 *data, size_t size, enum recovery_env_action action)
{
	const struct recovery_sbe1v1k_layout_desc *layout = recovery_sbe1v1k_layout_desc(profile);
	char bootargs[128];
	char boot_chainloader[128];
	char bootcmd[384];
	const struct recovery_env_update updates[] = {
		{ "bootargs", bootargs },
		{ "boot_chainloader", boot_chainloader },
		{ "do_boot", "run boot_chainloader" },
		{ "do_nothing", "true" },
		{ "bootcmd", bootcmd },
		{ RECOVERY_SBE1V1K_LAYOUT_ENV, recovery_sbe1v1k_layout_name(profile) },
	};
	const size_t update_count = ARRAY_SIZE(updates);

	if (!layout)
		return -EINVAL;
	if (snprintf(bootargs, sizeof(bootargs),
		     "console=ttyMSM0,115200n8 rootwait root=%s",
		     layout->rootarg) >= sizeof(bootargs))
		return -ENOSPC;
	if (snprintf(boot_chainloader, sizeof(boot_chainloader),
		     "if mmc dev 0 0; then if mmc read 0x44000000 0x%llx 0x2000; then bootm 0x44000000; fi; fi",
		     (unsigned long long)layout->uboot_start) >=
	    sizeof(boot_chainloader))
		return -ENOSPC;
	if (snprintf(bootcmd, sizeof(bootcmd),
		     "echo \"Hit ctrl+c for shell...\"; if sleep 3; then setenv bootargs %s; run do_boot; else run do_nothing; fi;",
		     bootargs) >= sizeof(bootcmd))
		return -ENOSPC;
	if (action == ENV_CHECK_BOOT || action == ENV_READBACK) {
		const char *installed = recovery_env_find_value(data, size, "boot_chainloader");

		/* Only an installed profile may match the exact previous command. */
		if (action == ENV_CHECK_BOOT && installed && strcmp(installed, boot_chainloader) &&
		    snprintf(boot_chainloader, sizeof(boot_chainloader),
			     "mmc dev 0 0; mmc read 0x44000000 0x%llx 0x2000; bootm 0x44000000",
			     (unsigned long long)layout->uboot_start) >= sizeof(boot_chainloader))
			return -ENOSPC;
		return recovery_verify_env_updates(data, size, updates, update_count);
	}
	return recovery_update_env_data(data, size, updates, update_count);
}

/* An upstream Mainline install can retain the OEM tail. A GPT switch can
 * also leave the old boot command pointing into a now unnamed slot. This
 * evidence permits preflight only, never boot_ready or reuse of that FIT. */
static bool recovery_previous_boot(struct blk_desc *desc, u8 *data, size_t size,
				   const char *marker)
{
	enum recovery_sbe1v1k_layout previous;
	void *fit;
	size_t length;
	int ret;

	if ((!strcmp(marker, "mainline") || !strcmp(marker, "qwrt")) &&
	    (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_LARGE ||
	     active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_EXPANDED ||
	     (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_FACTORY && !factory_gap)))
		previous = !strcmp(marker, "qwrt") ? RECOVERY_SBE1V1K_LAYOUT_QWRT :
			RECOVERY_SBE1V1K_LAYOUT_MAINLINE;
	else if (!strcmp(marker, "expanded") &&
		 (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_MAINLINE ||
		  active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_LARGE))
		previous = RECOVERY_SBE1V1K_LAYOUT_EXPANDED;
	else if (!strcmp(marker, "large") &&
		 (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_MAINLINE ||
		  active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_EXPANDED))
		previous = RECOVERY_SBE1V1K_LAYOUT_LARGE;
	else
		return false;

	if (recovery_boot_env(previous, data, size, ENV_CHECK_BOOT) ||
	    recovery_read_loader_at(desc, recovery_sbe1v1k_layout_desc(previous), &fit, &length))
		return false;
	ret = recovery_validate_chainloader_fit(fit, length);
	free(fit);
	return !ret;
}


static int recovery_profile_env(enum recovery_sbe1v1k_layout profile,
				enum recovery_env_action action,
				struct recovery_status_led_ctrl *status_leds,
				size_t progress_base, bool *installed_tail)
{
	struct disk_partition part;
	struct blk_desc *desc;
	size_t env_bytes;
	u8 *env_buf;
	u32 crc;
	int ret;
	u8 *data;
	size_t size;

	ret = recovery_load_appsblenv(&env_buf, &env_bytes, &desc, &part);
	if (ret)
		return ret;

	ret = recovery_verify_appsblenv_crc(env_buf, env_bytes);
	if (ret)
		goto out;

	data = env_buf + RECOVERY_ENV_CRC_SIZE;
	size = env_bytes - RECOVERY_ENV_CRC_SIZE;
	if (action == ENV_PREFLIGHT_BOOT || action == ENV_PROBE) {
		const char *marker = recovery_env_find_value(data, size, RECOVERY_SBE1V1K_LAYOUT_ENV);
		const char *source;

		/* Resolve the shared map only during discovery, never on a later POST. */
		if (action == ENV_PROBE && active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_MAINLINE &&
		    marker && !strcmp(marker, "qwrt"))
			active_sbe1v1k_layout = profile = RECOVERY_SBE1V1K_LAYOUT_QWRT;
		source = recovery_sbe1v1k_layout_name(active_sbe1v1k_layout);

		if (marker && (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_FACTORY ||
			       strcmp(marker, source)) &&
		    !recovery_previous_boot(desc, data, size, marker)) {
			ret = -EPERM;
			goto out;
		}
		if (installed_tail)
			*installed_tail = marker && active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_FACTORY;
	}

	ret = recovery_boot_env(profile, data, size, action);
	if (ret || action != ENV_WRITE_BOOT)
		goto out;

	crc = crc32(0, env_buf + RECOVERY_ENV_CRC_SIZE,
		    env_bytes - RECOVERY_ENV_CRC_SIZE);
	memcpy(env_buf, &crc, sizeof(crc));

	if (blk_dwrite(desc, part.start, part.size, env_buf) != part.size) {
		printf("Failed to write updated APPSBLENV to eMMC\n");
		ret = -EIO;
		goto out;
	}

	blkcache_invalidate(desc->uclass_id, desc->devnum);
	memset(env_buf, 0, env_bytes);
	if (blk_dread(desc, part.start, part.size, env_buf) != part.size) {
		printf("Failed to read back updated APPSBLENV from eMMC\n");
		ret = -EIO;
		goto out;
	}

	ret = recovery_verify_appsblenv_crc(env_buf, env_bytes);
	if (ret)
		goto out;

	ret = recovery_boot_env(profile, data, size, ENV_READBACK);
	if (ret)
		goto out;

	recovery_debug_printf("APPSBLENV update verified\n");

	prog_write_done = progress_base + env_bytes;
	prog_done = prog_erase_done + prog_write_done;
	recovery_service_runtime(status_leds);

out:
	free(env_buf);
	return ret;
}

static bool recovery_loader_supports(enum recovery_sbe1v1k_layout profile, const void *fit)
{
	return profile != RECOVERY_SBE1V1K_LAYOUT_EXPANDED ||
		recovery_fit_string(fit, 0, "sbe1v1k,layout", "expanded-v1");
}

static bool recovery_is_web_update(const void *fit)
{
	return recovery_fit_string(fit, 0, "sbe1v1k,update", "yahuisme,sbe1v1k-web-uboot-v1");
}

static void recovery_fit_digest(const void *fit, size_t size, char *hex)
{
	u8 digest[SHA256_SUM_LEN];
	sha256_context sha;
	size_t i;

	sha256_starts(&sha);
	while (size) {
		size_t chunk = min_t(size_t, size, RECOVERY_MMC_WRITE_CHUNK);

		sha256_update(&sha, fit, chunk);
		fit = (const u8 *)fit + chunk;
		size -= chunk;
		recovery_watchdog_poll();
		if (recovery_stream.verifying)
			recovery_service_runtime(recovery_runtime_status_leds);
	}
	sha256_finish(&sha, digest);
	for (i = 0; i < sizeof(digest); i++)
		snprintf(hex + i * 2, 3, "%02x", digest[i]);
}

static bool recovery_boot_ready(void)
{
	const struct recovery_sbe1v1k_layout_desc *layout =
		recovery_sbe1v1k_layout_desc(active_sbe1v1k_layout);
	void *fit;
	size_t size;
	int ret;

	web_update_ready = false;
	if (install_block[0] || !layout ||
	    recovery_profile_env(active_sbe1v1k_layout, ENV_CHECK_BOOT, NULL, 0, NULL) ||
	    recovery_read_installed_chainloader_fit(layout, &fit, &size))
		return false;
	ret = recovery_validate_chainloader_fit(fit, size);
	if (!ret && !recovery_loader_supports(active_sbe1v1k_layout, fit))
		ret = -EINVAL;
	web_update_ready = !ret && recovery_is_web_update(fit);
	free(fit);
	return !ret;
}

/* Assistant installation is restricted to the network-loaded image. Never silently
 * reinstall a stale persistent FIT. Bind the copy to the digest seen by the PC. */
static int recovery_boot_image(void **copy, size_t *length)
{
	const ulong addr = RECOVERY_SBE1V1K_FIT_TFTP_ADDR;
	const void *fit = (const void *)addr;
	char hex[sizeof(boot_sha256)];
	size_t size;

	if (!recovery_ram_range_ok(addr, sizeof(struct fdt_header)) || fdt_check_header(fit))
		return -ENOEXEC;
	size = fit_get_size(fit);
	if (!recovery_ram_range_ok(addr, size) || recovery_validate_chainloader_fit(fit, size))
		return -ENOEXEC;
	recovery_fit_digest(fit, size, hex);
	if (!copy) {
		memcpy(boot_sha256, hex, sizeof(hex));
		return 0;
	}
	if (strcmp(boot_sha256, hex))
		return -EBADMSG;
	*copy = malloc(size);
	if (!*copy)
		return -ENOMEM;
	memcpy(*copy, fit, size);
	*length = size;
	return 0;
}

static int
recovery_change_sbe1v1k_profile(struct recovery_status_led_ctrl *status_leds,
				enum recovery_sbe1v1k_layout layout_id)
{
	const struct recovery_sbe1v1k_layout_desc *source =
		recovery_sbe1v1k_layout_desc(active_sbe1v1k_layout);
	const struct recovery_sbe1v1k_layout_desc *layout =
		recovery_sbe1v1k_layout_desc(layout_id);
	bool rebuild = layout != source;
	bool installed_tail = false, shared_slot;
	u8 *readback = NULL;
	void *fit;
	size_t size;
	int ret;

	if (!recovery_board_is_sbe1v1k() || !recovery_backend_is_mmc() || !boot_sha256[0] ||
	    !recovery_stream.validated || layout_id != recovery_stream.profile ||
	    (!source && active_sbe1v1k_layout != RECOVERY_SBE1V1K_LAYOUT_FACTORY) ||
	    !layout || (layout_id == RECOVERY_SBE1V1K_LAYOUT_QWRT && !qwrt_button_unlocked) ||
	    recv_off != RECOVERY_INSTALL_LEN ||
	    memcmp(recv_base, RECOVERY_SBE1V1K_REPARTITION_TOKEN, sizeof(RECOVERY_SBE1V1K_REPARTITION_TOKEN) - 1) ||
	    memcmp(recv_base + sizeof(RECOVERY_SBE1V1K_REPARTITION_TOKEN) - 1, recovery_stream.digest, 64))
		return -EPERM;

	ret = source ? recovery_verify_sbe1v1k_gpt(source, true) :
		recovery_check_sbe1v1k_map(active_sbe1v1k_layout);
	if (ret)
		return ret;
	ret = recovery_boot_image(&fit, &size);
	if (ret)
		return ret;
	ret = recovery_profile_env(layout_id, ENV_PREFLIGHT_BOOT, NULL, 0, &installed_tail);
	if (ret)
		goto out;
	/* A verified OEM-tail install shares Mainline's live P29 and P40.
	 * Keep the factory identity and mandatory GPT rebuild until readback. */
	if (installed_tail)
		source = &sbe1v1k_layout_mainline;
	shared_slot = rebuild && source && source->uboot_start == layout->uboot_start &&
		      source->uboot_size == layout->uboot_size;
	if (!recovery_loader_supports(layout_id, fit) ||
	    (shared_slot && !recovery_loader_supports(source->id, fit))) {
		ret = -EINVAL;
		goto out;
	}
	/* Reserve loader I/O memory while refusal still leaves the old GPT intact. */
	readback = recovery_alloc_loader_buffer(size);
	if (!readback) {
		ret = -ENOMEM;
		goto out;
	}

	/* New P28 is inside the live Mainline/QWRT overlay. Never zero it
	 * under the old GPT. Reject a stale boot image before any writes. */
	if (source == &sbe1v1k_layout_mainline && layout == &sbe1v1k_layout_expanded) {
		struct disk_partition part;
		struct blk_desc *desc;

		ret = recovery_get_mmc_part(source->data_part, &desc, &part);
		if (ret)
			goto out;
		ret = -EINVAL;
		if (desc->blksz != 512 || part.blksz != 512 || part.start != source->data_start ||
		    part.size != source->data_size || layout->kernel_start < part.start ||
		    layout->kernel_start - part.start >= part.size)
			goto out;
		ret = -EIO;
		if (blk_dread(desc, layout->kernel_start, 1, readback) != 1)
			goto out;
		ret = -EINVAL;
		if (genimg_get_format(readback) != IMAGE_FORMAT_INVALID)
			goto out;
	}

	prog_phase = 2;
	prog_erase_done = 0;
	prog_erase_total = RECOVERY_MMC_ERASE_PROGRESS_STEPS;
	prog_write_done = 0;
	prog_write_total = size + RECOVERY_APPSBLENV_SIZE;
	prog_total = prog_erase_total + prog_write_total;
	prog_done = 0;
	recovery_service_runtime(status_leds);

	/* A failed P40 write must not leave a new GPT with an unverifiable
	 * previous boot profile. Read back the shared loader before switching. */
	if (shared_slot) {
		ret = recovery_install_chainloader_fit(source, status_leds, fit, size, readback);
		if (ret)
			goto out;
	}
	if (rebuild) {
		ret = recovery_write_sbe1v1k_gpt(layout, source);
		if (ret)
			goto out;
		/* Backups follow the verified disk even if the environment write fails. */
		ret = recovery_verify_sbe1v1k_gpt(layout, true);
		if (ret)
			goto out;
		active_sbe1v1k_layout = layout_id;
	}
	if (!shared_slot)
		ret = recovery_install_chainloader_fit(layout, status_leds, fit, size, readback);
out:
	free(readback);
	free(fit);
	if (ret)
		return ret;
	ret = recovery_profile_env(layout_id, ENV_WRITE_BOOT, status_leds, size, NULL);
	if (!ret)
		ret = recovery_apply_sbe1v1k_layout(layout_id);
	return ret;
}

static void recovery_service_runtime(struct recovery_status_led_ctrl *status_leds)
{
	struct udevice *udev = eth_get_current();
	struct netif *netif = net_lwip_get_netif();

	if (udev && eth_is_active(udev) && netif)
		net_lwip_rx(udev, netif);
	if (status_leds)
		recovery_status_led_poll(status_leds);
	WATCHDOG_RESET();
}

/* The upload budget follows physical geometry. */
static unsigned long recovery_firmware_limit(enum recovery_sbe1v1k_layout profile)
{
	unsigned long limit = env_get_hex("recovery_max", 0);
	unsigned long max_size = profile == RECOVERY_SBE1V1K_LAYOUT_LARGE ?
		1024UL << 20 : profile == RECOVERY_SBE1V1K_LAYOUT_EXPANDED ?
		545UL << 20 : 129UL << 20; /* 32 + 512 MiB plus archive overhead */

	return limit ? min(limit, max_size) : max_size;
}

/* Only dynamic endpoints here; static files come from fsdata */

static void recovery_http_static_file(struct fs_file *file, const char *data,
				      int len)
{
	file->data = data;
	file->len = len;
	/* Dynamic reads are enabled for backup streams. Static data is complete. */
	file->index = len;
	file->pextension = NULL;
	file->flags = FS_FILE_FLAGS_HEADER_INCLUDED;
}

static int recovery_http_error(struct fs_file *file, const char *status,
			       const char *message)
{
	static char page_error[384];
	int body_len, header_len;

	body_len = strlen(message);
	header_len = snprintf(page_error, sizeof(page_error),
			      "HTTP/1.0 %s\r\n"
			      "Content-Type: text/plain\r\n"
			      "Cache-Control: no-store\r\n"
			      "Content-Length: %d\r\n"
			      "Connection: close\r\n\r\n%s",
			      status, body_len, message);
	if (header_len < 0 || header_len >= sizeof(page_error))
		return 0;

	recovery_http_static_file(file, page_error, header_len);
	return 1;
}

static void recovery_partition_display_name(const char *name, char *safe,
					    size_t safe_len)
{
	size_t i;

	if (!safe_len)
		return;

	for (i = 0; name && name[i] && i + 1 < safe_len; i++) {
		unsigned char c = name[i];

		safe[i] = c >= 0x20 && c <= 0x7e && c != '"' && c != '\\' ?
			  c : '_';
	}
	safe[i] = '\0';
}

static void recovery_partition_filename(const char *name, char *safe,
					size_t safe_len)
{
	size_t i;

	if (!safe_len)
		return;

	for (i = 0; name && name[i] && i + 1 < safe_len; i++) {
		unsigned char c = name[i];

		if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
		    (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.')
			safe[i] = c;
		else
			safe[i] = '_';
	}
	safe[i] = '\0';
}

/* A failed generic lookup is not proof of a hole. For backup only, a
 * different tail label need not invalidate an otherwise proven empty P30. */
static int recovery_check_empty_p30(struct blk_desc *desc)
{
	struct blk_desc *device;
	const gpt_header *header;
	const gpt_entry *entries;
	u8 *buf;
	int ret;

	ret = recovery_read_primary_gpt(false, &device, &buf);
	if (ret)
		return -EIO;
	header = (const gpt_header *)(buf + 512);
	entries = (const gpt_entry *)(buf + 1024);
	ret = device != desc ||
	      le32_to_cpu(header->num_partition_entries) <
		      recovery_partition_count(RECOVERY_SBE1V1K_LAYOUT_EXPANDED) ||
	      memchr_inv(&entries[29], 0, sizeof(*entries)) ? -EIO : -ENOENT;
	free(buf);
	return ret;
}

static int recovery_backup_source_from_partition(struct blk_desc *desc,
						 int number,
						 struct recovery_backup_source *source,
						 u8 **factory)
{
	struct disk_partition part;
	char raw_name[PART_NAME_LEN + 1];
	char safe_name[PART_NAME_LEN + 1];
	ulong blksz;
	int ret;

	/* Use the pinned primary snapshot for OEM backups. Generic partition
	 * lookup can hide the tail when it overlaps the secondary GPT. */
	if (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_FACTORY) {
		struct blk_desc *device;
		const gpt_entry *entry;
		int i;

		if (number < 1 || number > 43 - factory_compact ||
		    (number == 26 && factory_gap && !factory_compact))
			return -ENOENT;
		if (!*factory) {
			ret = recovery_read_sbe1v1k_map(active_sbe1v1k_layout, &device, factory, false);
			if (ret || device != desc)
				return -EIO;
		}
		entry = (const gpt_entry *)(*factory + 1024) + number - 1;
		part.start = le64_to_cpu(entry->starting_lba);
		part.size = le64_to_cpu(entry->ending_lba) + 1 - part.start;
		part.blksz = desc->blksz;
		memset(part.name, 0, sizeof(part.name));
		for (i = 0; i < sizeof(part.name) - 1 && entry->partition_name[i]; i++)
			part.name[i] = le16_to_cpu(entry->partition_name[i]);
	} else {
		ret = part_get_info(desc, number, &part);
		/* A profile probe alone cannot prove slot 30 is unused. Surface
		 * populated entries; only skip a hole confirmed by the live GPT. */
		if (ret && active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_EXPANDED && number == 30)
			return recovery_check_empty_p30(desc);
		if (ret || !part.size)
			return number <= recovery_partition_count(active_sbe1v1k_layout) ? -EIO : -ENOENT;
	}

	blksz = part.blksz ?: desc->blksz;
	if (!blksz || (unsigned long long)part.size > ~0ULL / blksz)
		return -EOVERFLOW;

	memset(source, 0, sizeof(*source));
	memcpy(raw_name, part.name, PART_NAME_LEN);
	raw_name[PART_NAME_LEN] = '\0';
	recovery_partition_display_name(raw_name, source->name,
					sizeof(source->name));
	recovery_partition_filename(raw_name, safe_name, sizeof(safe_name));

	source->hwpart = EMMC_HWPART_DEFAULT;
	source->number = number;
	source->start = part.start;
	source->blocks = part.size;
	source->blksz = blksz;
	source->bytes = (unsigned long long)part.size * blksz;
	snprintf(source->filename, sizeof(source->filename), "p%02d-%s.img",
		 number, safe_name[0] ? safe_name : "partition");
	return 0;
}

static int recovery_backup_source_from_boot(struct blk_desc *desc,
					    int boot_index,
					    struct recovery_backup_source *source)
{
	int hwpart = EMMC_HWPART_BOOT1 + boot_index;
	int ret;

	ret = blk_dselect_hwpart(desc, hwpart);
	if (ret)
		return ret;
	if (!desc->blksz || !desc->lba ||
	    (unsigned long long)desc->lba > ~0ULL / desc->blksz)
		return -EOVERFLOW;

	memset(source, 0, sizeof(*source));
	source->hwpart = hwpart;
	source->start = 0;
	source->blocks = desc->lba;
	source->blksz = desc->blksz;
	source->bytes = (unsigned long long)desc->lba * desc->blksz;
	snprintf(source->name, sizeof(source->name), "eMMC boot%d", boot_index);
	snprintf(source->filename, sizeof(source->filename), "emmc-boot%d.img",
		 boot_index);
	return 0;
}

/* boot0, boot1, then every valid GPT partition in the user area. */
static int recovery_backup_next_source(struct blk_desc *desc,
				       unsigned int *cursor,
				       struct recovery_backup_source *source, u8 **factory)
{
	unsigned int p;
	int ret;

	if (*cursor < 2) {
		unsigned int boot_index = *cursor;

		(*cursor)++;
		ret = recovery_backup_source_from_boot(desc, boot_index, source);
		return ret ? ret : 1;
	}

	ret = blk_dselect_hwpart(desc, EMMC_HWPART_DEFAULT);
	if (ret)
		return ret;

	for (p = *cursor - 1; p <= MAX_SEARCH_PARTITIONS; p++) {
		*cursor = p + 2;
		ret = recovery_backup_source_from_partition(desc, p, source, factory);
		if (!ret)
			return 1;
		if (ret != -ENOENT)
			return ret;
	}

	return 0;
}

static int recovery_backup_restore_user(struct recovery_backup_file *backup)
{
	int ret;

	if (backup->user_restored)
		return 0;

	ret = blk_dselect_hwpart(backup->desc, EMMC_HWPART_DEFAULT);
	if (ret) {
		printf("httpd: failed to restore eMMC user area after backup: %d\n",
		       ret);
		return ret;
	}

	backup->user_restored = true;
	return 0;
}

static int recovery_backup_append_source_json(char *json, size_t json_size,
					      size_t *off, bool comma,
					      const struct recovery_backup_source *source)
{
	int boot_index;
	int ret;

	if (source->number) {
		ret = recovery_appendf(json, json_size, off,
				       "%s{\"id\":\"partition-%d\",\"kind\":\"gpt\",",
				       comma ? "," : "", source->number);
		if (ret)
			return ret;
		ret = recovery_appendf(json, json_size, off,
				       "\"path\":\"/backup/partition-%d.bin\",\"number\":%d,",
				       source->number, source->number);
		if (ret)
			return ret;
		ret = recovery_appendf(json, json_size, off,
				       "\"name\":\"%s\",\"start\":%llu,\"blocks\":%llu,",
				       source->name,
				       (unsigned long long)source->start,
				       (unsigned long long)source->blocks);
		if (ret)
			return ret;
		return recovery_appendf(json, json_size, off,
			"\"block_size\":%lu,\"size\":%llu}",
			source->blksz, source->bytes);
	}

	boot_index = source->hwpart - EMMC_HWPART_BOOT1;
	ret = recovery_appendf(json, json_size, off,
			       "%s{\"id\":\"boot%d\",\"kind\":\"hardware\",",
			       comma ? "," : "", boot_index);
	if (ret)
		return ret;
	ret = recovery_appendf(json, json_size, off,
			       "\"path\":\"/backup/boot%d.bin\",\"name\":\"%s\",",
			       boot_index, source->name);
	if (ret)
		return ret;
	ret = recovery_appendf(json, json_size, off,
			       "\"start\":0,\"blocks\":%llu,\"block_size\":%lu,",
			       (unsigned long long)source->blocks,
			       source->blksz);
	if (ret)
		return ret;
	return recovery_appendf(json, json_size, off, "\"size\":%llu}",
				 source->bytes);
}

/* A delayed request owns storage from acceptance through completion. */
static bool recovery_storage_busy(void)
{
	return post_connection || flash_request || prepare_request ||
	       recovery_stream.verifying ||
	       (prog_phase > 0 && prog_phase < 3) || prog_reboot || reboot_request;
}

static int recovery_open_partitions(struct fs_file *file)
{
	static char page[RECOVERY_PARTITIONS_JSON_MAX + 256];
	static char json[RECOVERY_PARTITIONS_JSON_MAX];
	struct recovery_backup_source source;
	struct blk_desc *desc;
	unsigned int cursor = 0;
	u8 *factory = NULL;
	size_t off = 0;
	int count = 0;
	int header_len;
	int ret;

	if (recovery_backup_active)
		return recovery_http_error(file, "409 Conflict",
					   "A backup stream is already active.\n");
	if (recovery_storage_busy() || (recovery_stream.data && prog_phase != 3))
		return recovery_http_error(file, "409 Conflict",
					   "A destructive storage operation is active.\n");

	ret = blk_get_device_by_str("mmc", recovery_mmcdev(), &desc);
	if (ret < 0)
		return recovery_http_error(file, "503 Service Unavailable",
					   "eMMC device is unavailable.\n");

	off += snprintf(json + off, sizeof(json) - off, "{\"partitions\":[");
	while ((ret = recovery_backup_next_source(desc, &cursor, &source, &factory)) > 0) {
		ret = recovery_backup_append_source_json(json, sizeof(json), &off,
							 count, &source);
		if (ret)
			break;
		count++;
	}
	free(factory);
	if (blk_dselect_hwpart(desc, EMMC_HWPART_DEFAULT) && ret >= 0)
		ret = -EIO;
	if (ret < 0)
		return recovery_http_error(file, "503 Service Unavailable",
					   "Cannot enumerate all eMMC partitions.\n");

	memcpy(json + off, "]}\n", sizeof("]}\n"));
	off += sizeof("]}\n") - 1;
	header_len = snprintf(page, sizeof(page),
			      "HTTP/1.0 200 OK\r\n"
			      "Content-Type: application/json\r\n"
			      "Cache-Control: no-store\r\n"
			      "Content-Length: %lu\r\n"
			      "Connection: close\r\n\r\n",
			      (ulong)off);
	if (header_len < 0 || header_len + off > sizeof(page))
		return 0;

	memcpy(page + header_len, json, off);
	recovery_http_static_file(file, page, header_len + off);
	return 1;
}

static int recovery_backup_partition_number(const char *path)
{
	const char *prefix = "backup/partition-";
	unsigned int number = 0;

	if (strncmp(path, prefix, strlen(prefix)))
		return -ENOENT;

	path += strlen(prefix);
	if (*path < '0' || *path > '9')
		return -EINVAL;
	while (*path >= '0' && *path <= '9') {
		number = number * 10 + (*path++ - '0');
		if (number > MAX_SEARCH_PARTITIONS)
			return -EINVAL;
	}
	if (strcmp(path, ".bin") || !number)
		return -EINVAL;

	return number;
}

enum recovery_backup_request {
	RECOVERY_BACKUP_REQUEST_NONE = 0,
	RECOVERY_BACKUP_REQUEST_PARTITION,
	RECOVERY_BACKUP_REQUEST_BOOT0,
	RECOVERY_BACKUP_REQUEST_BOOT1,
	RECOVERY_BACKUP_REQUEST_INVALID,
};

static enum recovery_backup_request
recovery_backup_parse_request(const char *path, int *number)
{
	int ret;

	if (!strcmp(path, "backup/boot0.bin"))
		return RECOVERY_BACKUP_REQUEST_BOOT0;
	if (!strcmp(path, "backup/boot1.bin"))
		return RECOVERY_BACKUP_REQUEST_BOOT1;

	ret = recovery_backup_partition_number(path);
	if (ret == -ENOENT)
		return RECOVERY_BACKUP_REQUEST_NONE;
	if (ret < 0)
		return RECOVERY_BACKUP_REQUEST_INVALID;
	*number = ret;
	return RECOVERY_BACKUP_REQUEST_PARTITION;
}

static int recovery_open_backup(struct fs_file *file, const char *path)
{
	struct recovery_backup_file *backup;
	struct recovery_backup_source source;
	struct blk_desc *desc;
	lbaint_t cache_blocks;
	size_t cache_capacity = 0;
	enum recovery_backup_request request;
	const char *error_message = "Cannot prepare eMMC backup.\n";
	const char *error_status = "503 Service Unavailable";
	int header_len;
	int number = 0;
	int ret;

	request = recovery_backup_parse_request(path, &number);
	if (request == RECOVERY_BACKUP_REQUEST_NONE)
		return 0;
	if (request == RECOVERY_BACKUP_REQUEST_INVALID)
		return recovery_http_error(file, "400 Bad Request",
					   "Invalid partition backup path.\n");
	if (recovery_backup_active)
		return recovery_http_error(file, "409 Conflict",
					   "A backup stream is already active.\n");
	if (recovery_storage_busy() || (recovery_stream.data && prog_phase != 3))
		return recovery_http_error(file, "409 Conflict",
					   "A destructive storage operation is active.\n");

	ret = blk_get_device_by_str("mmc", recovery_mmcdev(), &desc);
	if (ret < 0)
		return recovery_http_error(file, "503 Service Unavailable",
					   "eMMC device is unavailable.\n");

	backup = calloc(1, sizeof(*backup));
	if (!backup)
		return recovery_http_error(file, "503 Service Unavailable",
					   "Cannot allocate backup state.\n");

	backup->desc = desc;
	if (request == RECOVERY_BACKUP_REQUEST_PARTITION) {
		u8 *factory = NULL;

		ret = blk_dselect_hwpart(desc, EMMC_HWPART_DEFAULT);
		if (!ret)
			ret = recovery_backup_source_from_partition(desc, number, &source, &factory);
		free(factory);
	} else {
		ret = recovery_backup_source_from_boot(desc,
						       request ==
						       RECOVERY_BACKUP_REQUEST_BOOT1,
						       &source);
	}
	if (ret) {
		if (ret == -ENOENT) {
			error_status = "404 Not Found";
			error_message = "Partition does not exist.\n";
		}
		goto error;
	}

	backup->source = source;
	backup->next_lba = source.start;
	backup->blocks_left = source.blocks;
	backup->blksz = source.blksz;
	cache_blocks = RECOVERY_MMC_BACKUP_CHUNK / source.blksz;
	if (!cache_blocks) {
		error_status = "500 Internal Server Error";
		error_message = "eMMC block size exceeds backup buffer.\n";
		goto error;
	}
	if (cache_blocks > source.blocks)
		cache_blocks = source.blocks;
	cache_capacity = cache_blocks * source.blksz;

	backup->cache = memalign(ARCH_DMA_MINALIGN, cache_capacity);
	if (!backup->cache) {
		error_message = "Cannot allocate backup buffer.\n";
		goto error;
	}
	backup->cache_capacity = cache_capacity;

	header_len = snprintf(backup->http_header,
			      sizeof(backup->http_header),
			      "HTTP/1.0 200 OK\r\n"
			      "Content-Type: application/octet-stream\r\n"
			      "Content-Disposition: attachment; "
			      "filename=\"sbe1v1k-%s\"\r\n"
			      "Cache-Control: no-store\r\n"
			      "Content-Length: %llu\r\n"
			      "Connection: close\r\n\r\n",
			      source.filename, source.bytes);
	if (header_len < 0 || header_len >= sizeof(backup->http_header))
		goto error;
	backup->http_header_len = header_len;

	backup->magic = RECOVERY_BACKUP_MAGIC;
	backup->active_counted = true;
	recovery_backup_active++;

	file->data = NULL;
	file->len = INT_MAX;
	file->index = 0;
	file->pextension = (fs_file_extension *)backup;
	file->flags = FS_FILE_FLAGS_HEADER_INCLUDED;
	recovery_debug_printf("httpd: streaming backup of %s (%llu bytes)\n",
			      source.name, source.bytes);
	return 1;

error:
	blk_dselect_hwpart(desc, EMMC_HWPART_DEFAULT);
	free(backup->cache);
	free(backup);
	return recovery_http_error(file, error_status, error_message);
}

static int recovery_http_json(struct fs_file *file, char *page,
			      size_t page_size, const char *json, int json_len)
{
	int header_len;
	size_t body_len;

	if (json_len < 0)
		return 0;
	if ((size_t)json_len >= page_size)
		return 0;

	header_len = snprintf(page, page_size,
			      "HTTP/1.0 200 OK\r\n"
			      "Content-Type: application/json\r\n"
			      "Cache-Control: no-store\r\n"
			      "Content-Length: %d\r\n"
			      "Connection: close\r\n\r\n",
			      json_len);
	if (header_len < 0 || (size_t)header_len >= page_size)
		return 0;
	if ((size_t)json_len > page_size - header_len)
		return 0;

	body_len = json_len;
	memcpy(page + header_len, json, body_len);
	recovery_http_static_file(file, page, header_len + body_len);
	return 1;
}

static int recovery_open_status(struct fs_file *file)
{
	static char page[640];
	char json[448];
	int json_len;

	json_len = snprintf(json, sizeof(json),
			    "{\"in_progress\":%d,\"done\":%u,\"total\":%u,"
			    "\"erase_done\":%u,\"erase_total\":%u,"
			    "\"write_done\":%u,\"write_total\":%u,"
			    "\"prepared\":%d,\"ok\":%d,\"error\":%d,\"phase\":%d,"
			    "\"reboot\":%d,\"update_sha256\":\"%s\",\"update_id\":\"%s\"}\n",
			    prog_phase > 0 && prog_phase < 3,
			    (unsigned int)prog_done, (unsigned int)prog_total,
			    (unsigned int)prog_erase_done,
			    (unsigned int)prog_erase_total,
			    (unsigned int)prog_write_done,
			    (unsigned int)prog_write_total,
			    recovery_stream.prepared,
			    prog_phase == 3, prog_phase < 0, prog_phase,
			    prog_reboot, update_sha256, update_id);
	if (json_len < 0 || (size_t)json_len >= sizeof(json))
		return 0;

	return recovery_http_json(file, page, sizeof(page), json, json_len);
}

static int recovery_open_about(struct fs_file *file)
{
	const struct recovery_sbe1v1k_layout_desc *layout =
		recovery_sbe1v1k_layout_desc(active_sbe1v1k_layout);
	static char page[896];
	const char *layout_name = recovery_sbe1v1k_layout_name(active_sbe1v1k_layout);
	const char *factory = active_sbe1v1k_layout != RECOVERY_SBE1V1K_LAYOUT_FACTORY || prog_phase == -1 ?
		"" : factory_compact ? "compact" : factory_gap ? "gap" : "tail";
	char json[768];
	int json_len;
	const char *version = U_BOOT_VERSION
#ifdef U_BOOT_DATE
		" (" U_BOOT_DATE " - " U_BOOT_TIME " " U_BOOT_TZ ")"
#endif
		;

	json_len = snprintf(json, sizeof(json),
			    "{\"sbe_api\":4,\"boot_ready\":%d,\"boot_sha256\":\"%s\",\"u_boot\":\"%s\","
			    "\"install_block\":\"%s\",\"qwrt_unlocked\":%d,"
			    "\"layout\":\"%s\",\"factory_source\":\"%s\",\"kernel_pad\":%lu,\"firmware_max\":%lu,"
			    "\"rootarg\":\"%s\",\"uboot_part\":\"%s\",\"firmware_locked\":%d,\"backup_active\":%u,\"web_update\":%d}\n",
			    boot_ready, boot_sha256, version, install_block, qwrt_button_unlocked,
			    layout_name, factory,
			    layout ? (ulong)layout->kernel_pad : 0UL,
			    layout ? recovery_firmware_limit(layout->id) : 0UL,
			    layout ? layout->rootarg : "", layout ? layout->uboot_part : "",
			    !layout || install_block[0] || prog_phase == -1 ||
			    (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_QWRT && !qwrt_button_unlocked),
			    recovery_backup_active,
			    boot_ready && web_update_ready && !boot_sha256[0] && prog_phase != -1);
	if (json_len < 0 || (size_t)json_len >= sizeof(json))
		return 0;

	return recovery_http_json(file, page, sizeof(page), json, json_len);
}

/* lwIP httpd custom file hooks; static files continue to use fsdata. */
int fs_open_custom(struct fs_file *file, const char *name)
{
	static const char page_ok[] =
		"HTTP/1.0 200 OK\r\n"
		"Content-Type: text/plain\r\n"
		"Cache-Control: no-store\r\n"
		"Content-Length: 2\r\n"
		"Connection: close\r\n\r\n"
		"OK";
	const char *p;

	if (!file || !name)
		return 0;

	memset(file, 0, sizeof(*file));
	p = *name == '/' ? name + 1 : name;

	if (!strcmp(p, "partitions"))
		return recovery_open_partitions(file);
	if (!strncmp(p, "backup/", 7))
		return recovery_open_backup(file, p);
	if (!strcmp(p, "status"))
		return recovery_open_status(file);
	if (!strcmp(p, "about"))
		return recovery_open_about(file);
	if (!strcmp(p, "ok")) {
		recovery_http_static_file(file, page_ok, sizeof(page_ok) - 1);
		return 1;
	}

	return 0;
}

void fs_close_custom(struct fs_file *file)
{
	struct recovery_backup_file *backup;

	if (!file || !file->pextension)
		return;

	backup = (struct recovery_backup_file *)file->pextension;
	if (backup->magic != RECOVERY_BACKUP_MAGIC)
		return;

	recovery_backup_restore_user(backup);
	backup->magic = 0;
	if (backup->active_counted && recovery_backup_active)
		recovery_backup_active--;
	free(backup->cache);
	free(backup);
	file->pextension = NULL;
}

static int recovery_backup_fill_cache(struct recovery_backup_file *backup)
{
	lbaint_t blocks;
	int ret;

	if (!backup->blocks_left)
		return 0;
	if (backup->desc->hwpart != backup->source.hwpart) {
		ret = blk_dselect_hwpart(backup->desc, backup->source.hwpart);
		if (ret) {
			printf("httpd: cannot select eMMC hwpart %d for backup: %d\n",
			       backup->source.hwpart, ret);
			goto read_error;
		}
	}

	blocks = backup->cache_capacity / backup->blksz;
	if (!blocks)
		goto read_error;
	if (blocks > backup->blocks_left)
		blocks = backup->blocks_left;
	if (blk_dread(backup->desc, backup->next_lba, blocks,
		      backup->cache) != blocks) {
		printf("httpd: eMMC backup read failed on hwpart %d at block "
		       LBAF "\n", backup->source.hwpart, backup->next_lba);
		goto read_error;
	}

	backup->next_lba += blocks;
	backup->blocks_left -= blocks;
	backup->cache_len = blocks * backup->blksz;
	backup->cache_off = 0;
	recovery_watchdog_poll();
	return 1;

read_error:
	backup->blocks_left = 0;
	backup->cache_len = 0;
	backup->cache_off = 0;
	return -EIO;
}

static int recovery_read_backup_single(struct recovery_backup_file *backup,
				       char *buffer, int count)
{
	int copied = 0;

	while (copied < count) {
		size_t available;
		size_t todo;
		int ret;

		if (backup->cache_off >= backup->cache_len) {
			ret = recovery_backup_fill_cache(backup);
			if (ret <= 0)
				break;
		}

		available = backup->cache_len - backup->cache_off;
		todo = min_t(size_t, available, count - copied);
		memcpy(buffer + copied, backup->cache + backup->cache_off, todo);
		backup->cache_off += todo;
		copied += todo;
	}

	if (!backup->blocks_left && backup->cache_off >= backup->cache_len)
		recovery_backup_restore_user(backup);
	return copied ? copied : FS_READ_EOF;
}

static int recovery_read_backup(struct recovery_backup_file *backup,
				char *buffer, int count)
{
	int copied = 0;
	int read;

	if (backup->http_header_off < backup->http_header_len) {
		size_t available = backup->http_header_len -
				   backup->http_header_off;
		size_t todo = min_t(size_t, available, count);

		memcpy(buffer, backup->http_header + backup->http_header_off, todo);
		backup->http_header_off += todo;
		copied += todo;
	}
	if (copied == count)
		return copied;

	read = recovery_read_backup_single(backup, buffer + copied,
					   count - copied);
	if (read > 0)
		copied += read;
	return copied ? copied : read;
}

int fs_read_custom(struct fs_file *file, char *buffer, int count)
{
	struct recovery_backup_file *backup;
	u32_t left;
	int read;
	bool finished;

	if (!file || !buffer || count <= 0)
		return FS_READ_EOF;

	backup = (struct recovery_backup_file *)file->pextension;
	if (backup && backup->magic == RECOVERY_BACKUP_MAGIC) {
		read = recovery_read_backup(backup, buffer, count);
		finished = !backup->blocks_left &&
			   backup->cache_off >= backup->cache_len;
		finished = finished &&
			   backup->http_header_off >= backup->http_header_len;
		if (read < 0 || finished) {
			recovery_backup_restore_user(backup);
			file->index = file->len;
		} else if (file->index > file->len - read - 1) {
			/* Keep lwIP's int-sized cursor live for partitions over 2 GiB. */
			file->index = 0;
		} else {
			file->index += read;
		}
		return read;
	}

	left = file->len - file->index;
	if (left <= 0)
		return FS_READ_EOF;
	if ((u32_t)count > left)
		count = left;
	memcpy(buffer, file->data + file->index, count);
	file->index += count;
	return count;
}

/* bytes_left for custom files is handled by fs_read_custom + file->index; */

/* HTTP POST handlers */
/* Accept exactly the profile and board sent by the paired clients. */
static bool recovery_firmware_query(const char *query, enum recovery_sbe1v1k_layout profile)
{
	if (profile == RECOVERY_SBE1V1K_LAYOUT_MAINLINE)
		return !strcmp(query, "?format=tar&profile=mainline&board=askey_sbe1v1k");
	if (profile == RECOVERY_SBE1V1K_LAYOUT_EXPANDED)
		return !strcmp(query, "?format=tar&profile=expanded&board=askey_sbe1v1k");
	if (profile == RECOVERY_SBE1V1K_LAYOUT_LARGE)
		return !strcmp(query, "?format=tar&profile=large&board=askey_sbe1v1k");
	if (profile == RECOVERY_SBE1V1K_LAYOUT_QWRT && qwrt_button_unlocked)
		return !strcmp(query, "?format=tar&profile=qwrt&board=askey_sbe1v1k");
	return false;
}

/* A final POST can lose its receipt. Echo its nonce only after admission.
 * Untagged API 4 clients retain the exact original query contract. */
static bool recovery_write_query(const char *query, enum recovery_sbe1v1k_layout profile,
				 const char **write_id)
{
	const char *id = strstr(query, "&id=");
	char base[sizeof("?format=tar&profile=mainline&board=askey_sbe1v1k")];
	size_t i, len;

	if (!id)
		return recovery_firmware_query(query, profile);
	len = id - query;
	id += 4;
	if (len >= sizeof(base) || strlen(id) != sizeof(update_id) - 1)
		return false;
	for (i = 0; id[i]; i++)
		if (!strchr("0123456789abcdef", id[i]))
			return false;
	memcpy(base, query, len);
	base[len] = '\0';
	if (!recovery_firmware_query(base, profile))
		return false;
	*write_id = id;
	return true;
}

static int recovery_layout_from_uri(const char *uri,
				    enum recovery_sbe1v1k_layout *layout)
{
	const char *value = strchr(uri, '?');
	const char *prefix;

	/* Bind a destructive choice to the observed source. No implicit target. */
	if (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_MAINLINE)
		prefix = "?from=mainline&layout=";
	else if (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_EXPANDED)
		prefix = "?from=expanded&layout=";
	else if (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_QWRT)
		prefix = "?from=qwrt&layout=";
	else if (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_LARGE)
		prefix = "?from=large&layout=";
	else if (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_FACTORY)
		prefix = "?from=factory&layout=";
	else
		return -EPERM;
	if (!value || strncmp(value, prefix, strlen(prefix)))
		return -EINVAL;
	value += strlen(prefix);
	if (!strcmp(value, "mainline"))
		*layout = RECOVERY_SBE1V1K_LAYOUT_MAINLINE;
	else if (!strcmp(value, "expanded"))
		*layout = RECOVERY_SBE1V1K_LAYOUT_EXPANDED;
	else if (!strcmp(value, "qwrt") && qwrt_button_unlocked)
		*layout = RECOVERY_SBE1V1K_LAYOUT_QWRT;
	else
		return -EINVAL;
	return 0;
}

static void recovery_free_update(void)
{
	free(update_fit);
	update_fit = NULL;
}

static bool recovery_begin_update(const char *query, size_t size)
{
	const char *prefix;
	const char *digest, *id;
	const size_t len = sizeof(update_sha256) - 1;
	size_t i;

	if (!boot_ready || !web_update_ready || boot_sha256[0] ||
	    size < sizeof(struct fdt_header) || size > RECOVERY_MAX_UBOOT_SIZE_MMC ||
	    size > recovery_uboot_limit())
		return false;
	if (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_MAINLINE)
		prefix = "?layout=mainline&sha256=";
	else if (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_EXPANDED)
		prefix = "?layout=expanded&sha256=";
	else if (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_QWRT)
		prefix = "?layout=qwrt&sha256=";
	else if (active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_LARGE)
		prefix = "?layout=large&sha256=";
	else
		return false;
	if (strncmp(query, prefix, strlen(prefix)))
		return false;
	digest = query + strlen(prefix);
	if (strlen(digest) != len + 4 + sizeof(update_id) - 1 ||
	    memcmp(digest + len, "&id=", 4))
		return false;
	id = digest + len + 4;
	for (i = 0; i < len; i++)
		if (!strchr("0123456789abcdef", digest[i]))
			return false;
	for (i = 0; id[i]; i++)
		if (!strchr("0123456789abcdef", id[i]))
			return false;

	update_fit = memalign(ARCH_DMA_MINALIGN, size);
	if (!update_fit)
		return false;
	memcpy(update_sha256, digest, len);
	update_sha256[len] = '\0';
	memcpy(update_id, id, sizeof(update_id));
	return true;
}

err_t httpd_post_begin(void *connection, const char *uri, const char *http_request,
                       u16_t http_request_len, int content_len, char *response_uri,
                       u16_t response_uri_len, u8_t *post_auto_wnd)
{
	static const char prepare[] = "/action/prepare/firmware";
	static const char upload[] = "/upload/firmware";
	static const char install[] = "/action/repartition";
	static const char commit[] = "/action/commit";
	static const char update[] = "/upload/uboot";
	enum recovery_sbe1v1k_layout target;
	const char *write_id = NULL;

	(void)http_request;
	(void)http_request_len;
	/*
	 * Throttle large uploads explicitly: recovery accepts firmware images
	 * that are much larger than a typical lwIP POST body and manual window
	 * updates avoid over-optimistic receive windows.
	 */
	if (post_auto_wnd)
		*post_auto_wnd = 0;
	/* A page reload must not clear a failed write. Phase -2 never erased. */
	if (prog_phase == -1 || recovery_storage_busy() || recovery_backup_active) {
		printf("httpd: rejecting POST while storage is locked or busy\n");
		strlcpy(response_uri, "/400.html", response_uri_len);
		return ERR_USE;
	}
	post_ok = 0;
	if (!recovery_board_is_sbe1v1k() || !recovery_backend_is_mmc() || content_len <= 0)
		goto reject;

	current_prepare_only = false;
	post_dest = recv_base;
	if (recovery_stream.prepared) {
		if (strncmp(uri, upload, sizeof(upload) - 1) ||
		    !recovery_write_query(uri + sizeof(upload) - 1, recovery_stream.profile, &write_id) ||
		    (write_id && recovery_stream.installing) ||
		    recovery_stream.total_expected != content_len ||
		    recovery_check_sbe1v1k_map(active_sbe1v1k_layout))
			goto reject;
		post_dest = recovery_stream.data;
		recovery_stream.prepared = false;
		prog_phase = 2;
	} else {
		if (recovery_stream.validated) {
			if (prog_phase == 5) {
				if (strncmp(uri, install, sizeof(install) - 1) ||
				    uri[sizeof(install) - 1] != '?' || !boot_sha256[0] ||
				    content_len != RECOVERY_INSTALL_LEN ||
				    recovery_layout_from_uri(uri, &target) || target != recovery_stream.profile)
					goto reject;
			} else if (prog_phase != 3 || !boot_ready || content_len != 64 ||
				   strncmp(uri, commit, sizeof(commit) - 1) ||
				   !recovery_write_query(uri + sizeof(commit) - 1, active_sbe1v1k_layout,
							 &write_id)) {
				goto reject;
			}
		} else if (!strncmp(uri, update, sizeof(update) - 1)) {
			if (!recovery_begin_update(uri + sizeof(update) - 1, content_len))
				goto reject;
			post_dest = update_fit;
		} else {
			if (strncmp(uri, prepare, sizeof(prepare) - 1) ||
			    uri[sizeof(prepare) - 1] != '?' || content_len > 10 ||
			    env_get_yesno("recovery_stream") != 1)
				goto reject;
			target = active_sbe1v1k_layout;
			if (recovery_firmware_query(uri + sizeof(prepare) - 1, target)) {
				if (!boot_ready)
					goto reject;
				recovery_stream.installing = false;
			} else {
				if (!boot_sha256[0] || recovery_layout_from_uri(uri, &target))
					goto reject;
				recovery_stream.installing = true;
			}
			recovery_stream.profile = target;
			current_prepare_only = true;
		}
		prog_phase = 0;
		prog_done = prog_total = 0;
		prog_erase_done = prog_erase_total = 0;
		prog_write_done = prog_write_total = 0;
		prog_reboot = 0;
	}
	if (!update_fit) {
		update_sha256[0] = '\0';
		strlcpy(update_id, write_id ? write_id : "", sizeof(update_id));
	}
	upload_done = 0;
	recv_off = 0;
	recv_total = content_len;
	post_ok = 1;
	post_connection = connection;
	return ERR_OK;

reject:
	strlcpy(response_uri, "/400.html", response_uri_len);
	return ERR_ARG;
}

err_t httpd_post_receive_data(void *connection, struct pbuf *p)
{
	struct pbuf *q;
	u16_t recved = 0;

	if (!post_ok || connection != post_connection) {
		pbuf_free(p);
		return ERR_ARG;
	}

	/* The POST length was checked before binding the destination. */
	for (q = p; q != NULL; q = q->next) {
		size_t avail = recv_total - recv_off;
		size_t clen = q->len;

		if (clen > avail) {
			recovery_fail();
			pbuf_free(p);
			return ERR_ARG;
		}
		memcpy(post_dest + recv_off, q->payload, clen);
		recv_off += clen;
	}
    recved = p->tot_len;
    pbuf_free(p);

    if (recv_off >= recv_total) {
        upload_done = 1;
    }

#if LWIP_HTTPD_POST_MANUAL_WND
    if (recved)
        httpd_post_data_recved(connection, recved);
#endif

    return ERR_OK;
}

void httpd_post_finished(void *connection, char *response_uri, u16_t response_uri_len)
{
	unsigned long requested_size;
	int ret;

	if (connection != post_connection) {
		strlcpy(response_uri, "/400.html", response_uri_len);
		return;
	}
	post_connection = NULL;
	if (!post_ok || !recv_total || recv_off != recv_total)
		goto fail;
	if (current_prepare_only) {
		recv_base[recv_off] = '\0';
		if (!recovery_string_is_uint((const char *)recv_base) || recv_off > 10)
			goto fail;
		ret = strict_strtoul((const char *)recv_base, 10, &requested_size);
		if (ret || requested_size < 1024 || requested_size > recovery_firmware_limit(recovery_stream.profile))
			goto fail;
		prepare_size = requested_size;
		prepare_request = -1;
		sys_timeout(RECOVERY_PREPARE_START_DELAY_MS, prepare_delay_cb, NULL);
	} else if (post_dest == recovery_stream.data ||
		   (recovery_stream.validated && recv_total == 64)) {
		if (recovery_stream.validated) {
			if (memcmp(recv_base, recovery_stream.digest, 64))
				goto fail;
			recovery_stream.installing = false;
			prog_phase = 2;
		}
		/* Run validation and I/O outside lwIP callbacks. */
		recovery_stream.verifying = true;
	} else {
		flash_request = -1;
		sys_timeout(FLASH_START_DELAY_MS, post_delay_cb, NULL);
	}
	/* HTTP acknowledges receipt only. Readback and completion are in /status. */
	strlcpy(response_uri, "/ok", response_uri_len);
	return;

fail:
	recovery_free_update();
	recovery_fail();
	recovery_mmc_stream_reset();
	strlcpy(response_uri, "/400.html", response_uri_len);
}

/* The web route never selects a target layout or changes GPT or APPSBLENV. */
static int recovery_update_boot(struct recovery_status_led_ctrl *status_leds)
{
	const struct recovery_sbe1v1k_layout_desc *layout =
		recovery_sbe1v1k_layout_desc(active_sbe1v1k_layout);
	char hex[sizeof(update_sha256)];
	u8 *readback;
	int ret;

	if (!layout || boot_sha256[0] || !boot_ready ||
	    recovery_verify_sbe1v1k_gpt(layout, true) ||
	    !recovery_boot_ready() || !web_update_ready)
		return -EPERM;
	recovery_fit_digest(update_fit, recv_total, hex);
	if (strcmp(hex, update_sha256) || fdt_check_header(update_fit) ||
	    fit_get_size(update_fit) != recv_total ||
	    recovery_validate_chainloader_fit(update_fit, recv_total) ||
	    !recovery_is_web_update(update_fit) ||
	    !recovery_loader_supports(active_sbe1v1k_layout, update_fit))
		return -EBADMSG;

	readback = recovery_alloc_loader_buffer(recv_total);
	if (!readback)
		return -ENOMEM;
	prog_erase_total = RECOVERY_MMC_ERASE_PROGRESS_STEPS;
	prog_write_total = recv_total;
	prog_total = prog_erase_total + prog_write_total;
	ret = recovery_install_chainloader_fit(layout, status_leds, update_fit, recv_total, readback);
	free(readback);
	return ret;
}

/* Re-probe after releasing staging memory, never after a possible write. */
static void recovery_fail_staged(void)
{
	recovery_mmc_stream_reset();
	if (!storage_touched)
		boot_ready = recovery_boot_ready();
	recovery_fail();
}

static int flash_image(struct recovery_status_led_ctrl *status_leds)
{
	int ret;

	if (update_fit) {
		ret = recovery_update_boot(status_leds);
		recovery_free_update();
	} else {
		boot_ready = false;
		ret = recovery_change_sbe1v1k_profile(status_leds, recovery_stream.profile);
	}
	if (!ret) {
		boot_ready = recovery_boot_ready();
		if (!boot_ready)
			ret = -EIO;
	}
	if (ret) {
		recovery_fail_staged();
	} else {
		prog_phase = 3;
	}
	return ret;
}

int run_http_recovery(void)
{
	struct udevice *udev = NULL;
	struct netif *netif = NULL;
	struct recovery_led_ctrl leds;
	struct recovery_status_led_ctrl status_leds;
	struct recovery_dhcp_server dhcp;
	bool use_status_leds = false;
	bool use_link_leds = false;
	bool eth_started = false;
	const char *old_allow_no_link;
	char *saved_allow_no_link = NULL;
	ulong timeout_ms;
	ulong start_ms;
	int rc;

	old_allow_no_link = env_get("eth_allow_no_link");
	if (old_allow_no_link) {
		saved_allow_no_link = strdup(old_allow_no_link);
		if (!saved_allow_no_link)
			return -ENOMEM;
	}
	env_set("eth_allow_no_link", "1");
	recovery_board_http_acl(true);

	recv_off = recv_total = 0;
	recovery_mmc_stream_reset();
	recovery_runtime_status_leds = &status_leds;
	post_ok = 0;
	post_connection = NULL;
	upload_done = 0;
	flash_request = 0;
	prepare_request = 0;
	prepare_size = 0;
	current_prepare_only = false;
	storage_touched = false;
	prog_phase = prog_reboot = 0;
	prog_done = prog_total = 0;
	prog_erase_done = prog_erase_total = 0;
	prog_write_done = prog_write_total = 0;
	reboot_request = 0;
	memset(&leds, 0, sizeof(leds));
	memset(&status_leds, 0, sizeof(status_leds));
	memset(&dhcp, 0, sizeof(dhcp));
	/* /about polls every second: probe once, recheck at destructive boundaries. */
	boot_sha256[0] = '\0';
	update_sha256[0] = update_id[0] = '\0';
	boot_ready = false;
	install_block = "";
	active_sbe1v1k_layout = RECOVERY_SBE1V1K_LAYOUT_UNKNOWN;
	if (recovery_board_is_sbe1v1k() && recovery_backend_is_mmc() &&
	    !recovery_detect_sbe1v1k_layout()) {
		const struct recovery_sbe1v1k_layout_desc *layout =
			recovery_sbe1v1k_layout_desc(active_sbe1v1k_layout);

		/* The inventory remains available when a write prerequisite fails. */
		if (layout && recovery_check_sbe1v1k_map(layout->id)) {
			install_block = "gpt";
		} else {
			rc = recovery_profile_env(layout ? layout->id : RECOVERY_SBE1V1K_LAYOUT_MAINLINE,
						  ENV_PROBE, NULL, 0, NULL);
			if (rc)
				install_block = rc == -EBADMSG ? "env_crc" :
						rc == -EPERM ? "profile" : "env";
			else {
				boot_ready = recovery_boot_ready();
				recovery_boot_image(NULL, NULL);
			}
		}
	}

	recovery_debug_printf("HTTP recovery: preparing board runtime\n");
	recovery_watchdog_poll();
	rc = recovery_status_led_init(&status_leds);
	if (!rc) {
		use_status_leds = true;
	} else {
		printf("Recovery status LEDs unavailable (%d)\n", rc);
		if (!recovery_board_is_sbe1v1k()) {
			printf("Fallback to link LEDs\n");
			recovery_led_init(&leds);
			use_link_leds = true;
		}
	}
	recovery_prepare_static_network();

	recovery_debug_printf("HTTP recovery: starting Ethernet\n");
	recovery_watchdog_poll();
	rc = net_lwip_eth_start();
	if (rc < 0) {
		printf("Failed to start Ethernet: %d\n", rc);
		goto out;
	}
	eth_started = true;
	recovery_watchdog_poll();

	/*
	 * A previous boot stage can leave the Ethernet device enumerated but
	 * without a current-device pointer (or in the passive state).  The
	 * normal eth_init() path usually repairs this, but the stock bootm /
	 * chainloader handoff does not guarantee it.  Resolve the default device
	 * and start it once more before rejecting recovery networking.
	 */
	udev = eth_get_current();
	if (!udev)
		udev = eth_get_dev();
	if (udev && !eth_is_active(udev)) {
		rc = eth_start_udev(udev);
		if (rc < 0)
			recovery_debug_printf("HTTP recovery: unable to restart Ethernet (%d)\n",
					      rc);
	}
	if (!udev || !eth_is_active(udev)) {
		printf("No active net device\n");
		rc = -ENODEV;
		goto out;
	}

	recovery_debug_printf("HTTP recovery: creating lwIP netif\n");
	netif = net_lwip_new_netif(udev);
	if (!netif) {
		rc = -ENODEV;
		goto out;
	}
	recovery_watchdog_poll();

	recovery_debug_printf("HTTP recovery: starting DHCP helper\n");
	rc = recovery_dhcp_server_init(&dhcp, netif);
	if (rc)
		printf("Failed to start recovery DHCP server: %d\n", rc);
	else
		net_lwip_set_recovery_dhcp_hook(recovery_dhcp_recv, &dhcp);

	recovery_debug_printf("HTTP recovery: starting HTTP server\n");
	httpd_init();
	recovery_debug_printf("HTTP recovery server listening on http://%s/\n",
			      ip4addr_ntoa(netif_ip4_addr(netif)));

	timeout_ms = env_get_ulong("recovery_timeout", 10, 0) * 1000;
	start_ms = get_timer(0);

	recovery_qwrt_button_init();
	while (1) {
		recovery_qwrt_button_poll();
		if (tstc()) {
			int c = getchar();

			if (c == 0x03) { /* Ctrl-C */
				recovery_debug_printf("Abort by user\n");
				break;
			}
		}
		/* net_lwip_rx() already runs sys_check_timeouts(). */
		net_lwip_rx(udev, netif);
		if (use_status_leds)
			recovery_status_led_poll(&status_leds);
		else if (use_link_leds)
			recovery_led_poll(&leds);
		if (recovery_stream.verifying) {
			rc = recovery_flash_firmware();
			if (!rc && recovery_stream.installing) {
				recovery_fit_digest(recovery_stream.data, recovery_stream.total_expected,
						    recovery_stream.digest);
				recovery_stream.verifying = false;
				recovery_stream.prepared_at = get_timer(0);
				prog_phase = 5;
				continue;
			}
			if (rc) {
				recovery_fail_staged();
				printf("Firmware validation or write failed: %d\n", rc);
			} else {
				recovery_mmc_stream_reset();
				prog_phase = 3;
				prog_reboot = 1;
				sys_timeout(REBOOT_DELAY_MS, reboot_delay_cb, NULL);
			}
		}
		if (prepare_request > 0) {
			recovery_debug_printf("Reserving memory for %lu bytes...\n",
					      (ulong)prepare_size);
			rc = recovery_mmc_stream_prepare(prepare_size);
			prepare_request = 0;
			if (rc) {
				recovery_fail_staged();
				printf("Firmware upload preparation failed: %d\n",
				       rc);
			} else {
				recovery_debug_printf("Ready for firmware upload.\n");
			}
		}
		if (flash_request > 0) {
			rc = flash_image(&status_leds);
			flash_request = 0;
			if (rc) {
				printf("Boot installation failed: %d\n", rc);
			} else if (update_sha256[0]) {
				prog_reboot = 1;
				sys_timeout(REBOOT_DELAY_MS, reboot_delay_cb, NULL);
			}
		}
		if (reboot_request)
			do_reset(NULL, 0, 0, NULL);
		if ((recovery_stream.prepared || prog_phase == 5) &&
		    !storage_touched && !recovery_storage_busy() &&
		    get_timer(recovery_stream.prepared_at) >= RECOVERY_PREPARE_TIMEOUT_MS) {
			recovery_mmc_stream_reset();
			recovery_fail();
		}
		if (timeout_ms && !post_ok && !upload_done && !flash_request &&
		    !reboot_request && prog_phase == 0 &&
			get_timer(start_ms) >= timeout_ms) {
			recovery_debug_printf("HTTP recovery timeout after %lums\n", timeout_ms);
			break;
		}
		recovery_watchdog_poll();
	}

	rc = 0;

out:
	recovery_free_update();
	recovery_runtime_status_leds = NULL;
	recovery_mmc_stream_reset();
	recovery_dhcp_server_stop(&dhcp);
	net_lwip_set_recovery_dhcp_hook(NULL, NULL);
	if (netif)
		net_lwip_remove_netif(netif);
	if (eth_started)
		net_lwip_eth_stop();
	recovery_status_led_stop(&status_leds);
	recovery_status_led_release(&status_leds);
	recovery_led_ctrl_free(&leds);
	recovery_board_http_acl(false);
	env_set("eth_allow_no_link", saved_allow_no_link);
	free(saved_allow_no_link);

	return rc;
}
