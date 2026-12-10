#pragma once

/// @file
/// TinyUSB's configuration for the RP2040 port: a USB device with one CDC (serial) interface, which carries the
/// protocol. The Pico SDK sets CFG_TUSB_MCU and CFG_TUSB_OS.

#define CFG_TUD_ENABLED 1
#define CFG_TUSB_RHPORT0_MODE OPT_MODE_DEVICE

/// Control endpoint packet size.
#define CFG_TUD_ENDPOINT0_SIZE 64

/// One CDC interface, and no other classes.
#define CFG_TUD_CDC 1
#define CFG_TUD_MSC 0
#define CFG_TUD_HID 0
#define CFG_TUD_MIDI 0
#define CFG_TUD_VENDOR 0

/// FIFOs between TinyUSB and the core: several frames each way (a frame is at most 64 bytes on the wire, plus COBS).
#define CFG_TUD_CDC_RX_BUFSIZE 1024
#define CFG_TUD_CDC_TX_BUFSIZE 1024

/// The CDC endpoints' packet size (full speed).
#define CFG_TUD_CDC_EP_BUFSIZE 64
