/// @file
/// USB descriptors for the RP2040 port: one CDC (serial) interface, with the flash chip's unique id as the serial
/// number so the host can tell boards apart. TinyUSB calls these functions while the host enumerates the board.

#include "pico/unique_id.h"
#include "tusb.h"

/// Raspberry Pi's vendor id and the Pico SDK's CDC product id, so the board shows up like any Pico SDK serial device.
#define EPSILON_USB_VID 0x2E8A
#define EPSILON_USB_PID 0x000A

/// String descriptor indices.
enum
{
    STR_LANGUAGE = 0,
    STR_MANUFACTURER,
    STR_PRODUCT,
    STR_SERIAL,
    STR_CDC,
    STR_COUNT,
};

/// Interface numbers: the CDC's notification interface and its data interface.
enum
{
    ITF_CDC = 0,
    ITF_CDC_DATA,
    ITF_COUNT,
};

/// Endpoints: CDC notifications (in), data out and data in.
#define EP_CDC_NOTIFY 0x81
#define EP_CDC_OUT 0x02
#define EP_CDC_IN 0x82

#define CONFIG_LENGTH (TUD_CONFIG_DESC_LEN + TUD_CDC_DESC_LEN)

/// The device descriptor. bcdUSB 2.0, because 2.1 makes Windows ask for a Microsoft OS 2.0 descriptor.
static const tusb_desc_device_t device_descriptor = {
    .bLength = sizeof(tusb_desc_device_t),
    .bDescriptorType = TUSB_DESC_DEVICE,
    .bcdUSB = 0x0200,
    .bDeviceClass = TUSB_CLASS_MISC,
    .bDeviceSubClass = MISC_SUBCLASS_COMMON,
    .bDeviceProtocol = MISC_PROTOCOL_IAD,
    .bMaxPacketSize0 = CFG_TUD_ENDPOINT0_SIZE,
    .idVendor = EPSILON_USB_VID,
    .idProduct = EPSILON_USB_PID,
    .bcdDevice = 0x0100,
    .iManufacturer = STR_MANUFACTURER,
    .iProduct = STR_PRODUCT,
    .iSerialNumber = STR_SERIAL,
    .bNumConfigurations = 1,
};

/// The configuration descriptor: one CDC interface pair, bus powered at up to 100 mA (the board has its own supply).
static const uint8_t config_descriptor[CONFIG_LENGTH] = {
    TUD_CONFIG_DESCRIPTOR(1, ITF_COUNT, 0, CONFIG_LENGTH, 0, 100),
    TUD_CDC_DESCRIPTOR(ITF_CDC, STR_CDC, EP_CDC_NOTIFY, 8, EP_CDC_OUT, EP_CDC_IN, CFG_TUD_CDC_EP_BUFSIZE),
};

/// The serial number: the flash chip's unique id in hex, filled in on first use.
static char serial_string[PICO_UNIQUE_BOARD_ID_SIZE_BYTES * 2 + 1];

/// The strings, by index (index 0 is the language, handled separately).
static const char* const strings[STR_COUNT] = {
    [STR_LANGUAGE] = "",
    [STR_MANUFACTURER] = "Epsilon Firmware",
    [STR_PRODUCT] = "Epsilon (BTT SKR Pico)",
    [STR_SERIAL] = serial_string,
    [STR_CDC] = "Epsilon",
};

/// @return The device descriptor.
const uint8_t* tud_descriptor_device_cb(void)
{
    return (const uint8_t*)&device_descriptor;
}

/// @param index The configuration (there is only one).
/// @return The configuration descriptor.
const uint8_t* tud_descriptor_configuration_cb(uint8_t index)
{
    (void)index;
    return config_descriptor;
}

/// Builds a string descriptor (UTF-16) in a static buffer.
/// @param index The string's index.
/// @param langid The language the host asked for (only English is offered).
/// @return The descriptor, or NULL for an unknown index.
const uint16_t* tud_descriptor_string_cb(uint8_t index, uint16_t langid)
{
    (void)langid;
    static uint16_t descriptor[32];
    if (serial_string[0] == '\0')
    {
        pico_get_unique_board_id_string(serial_string, sizeof(serial_string));
    }

    uint8_t length;
    if (index == STR_LANGUAGE)
    {
        descriptor[1] = 0x0409; // English (United States)
        length = 1;
    }
    else
    {
        if (index >= STR_COUNT)
        {
            return NULL;
        }
        const char* text = strings[index];
        for (length = 0; length < 31 && text[length] != '\0'; ++length)
        {
            descriptor[1 + length] = (uint16_t)text[length];
        }
    }
    // The first half-word is the descriptor's length in bytes (header included) and its type.
    descriptor[0] = (uint16_t)((TUSB_DESC_STRING << 8) | (2 * length + 2));
    return descriptor;
}
