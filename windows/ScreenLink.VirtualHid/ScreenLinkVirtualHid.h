/*
 * ScreenLinkVirtualHid —— 用户态与驱动共用的定义
 *
 * ⚠️ 这个头文件同时被 C 驱动和 C# 客户端使用，
 *    所以只能用 C 兼容的写法（不要用 C++ 的东西）。
 */

#ifndef _SCREENLINK_VIRTUALHID_H_
#define _SCREENLINK_VIRTUALHID_H_

//
// ---- 驱动 / 客户端都要一致的常量 ----
//

/* 虚拟 HID 设备的厂商/产品 ID（别跟真设备撞） */
#define SL_HID_VENDOR_ID              0x534C   /* 'SL' */
#define SL_HID_PRODUCT_ID             0x0001
#define SL_HID_VERSION                0x0100

/*
 * 虚拟 HID 键盘的输入报告长度（标准启动键盘：1 修饰 + 1 保留 + 6 键码）
 */
#define SL_KEY_REPORT_SIZE            8

/*
 * 注入通道 = 键盘 collection 里的一个 **feature 报告**（8 字节）。
 *
 * 报告描述符里**没有 Report ID**（启动键盘不能带 Report ID，
 * 带了 Windows 的 kbdhid 就不认了），所以 Report ID 是 0。
 *
 * 用户态用 HidD_SetFeature(设备, 8 字节, 0) 把"当前按下的键"送进来，
 * 驱动再把它当成输入报告提交给 VHF —— 系统就认为"有人按了这些键"。
 */
#define SL_CONTROL_REPORT_ID          0

#endif /* _SCREENLINK_VIRTUALHID_H_ */
