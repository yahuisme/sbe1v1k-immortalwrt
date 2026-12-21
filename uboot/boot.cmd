setenv serverip 192.168.255.2
tftpboot 0x80000000 initramfs.itb && bootm 0x80000000
