package ru.phonelink.tv

import android.content.Context
import android.hardware.usb.UsbConstants
import android.hardware.usb.UsbDevice
import android.hardware.usb.UsbDeviceConnection
import android.hardware.usb.UsbInterface
import android.hardware.usb.UsbManager

/**
 * Finds and opens the standard Android ADB USB interface.
 * ADB interface: class 0xff, subclass 0x42, protocol 0x01.
 * This only opens the USB endpoints; it does not yet speak the ADB protocol.
 */
object AdbUsbTransport {
    data class OpenResult(val connection: UsbDeviceConnection?, val message: String)

    fun findAdbInterface(device: UsbDevice): UsbInterface? {
        for (index in 0 until device.interfaceCount) {
            val usbInterface = device.getInterface(index)
            if (usbInterface.interfaceClass == 0xff &&
                usbInterface.interfaceSubclass == 0x42 &&
                usbInterface.interfaceProtocol == 0x01
            ) return usbInterface
        }
        return null
    }

    fun open(context: Context, device: UsbDevice): OpenResult {
        val manager = context.getSystemService(Context.USB_SERVICE) as UsbManager
        if (!manager.hasPermission(device)) return OpenResult(null, "Нет разрешения Android на USB-устройство.")
        val adbInterface = findAdbInterface(device)
            ?: return OpenResult(null, "На устройстве не найден стандартный ADB-интерфейс. Проверь USB-отладку и режим USB.")
        val input = (0 until adbInterface.endpointCount)
            .map { adbInterface.getEndpoint(it) }
            .firstOrNull { it.type == UsbConstants.USB_ENDPOINT_XFER_BULK && it.direction == UsbConstants.USB_DIR_IN }
        val output = (0 until adbInterface.endpointCount)
            .map { adbInterface.getEndpoint(it) }
            .firstOrNull { it.type == UsbConstants.USB_ENDPOINT_XFER_BULK && it.direction == UsbConstants.USB_DIR_OUT }
        if (input == null || output == null) {
            return OpenResult(null, "ADB-интерфейс найден, но bulk IN/OUT endpoints отсутствуют.")
        }
        val connection = manager.openDevice(device)
            ?: return OpenResult(null, "Android не смог открыть USB-соединение.")
        if (!connection.claimInterface(adbInterface, true)) {
            connection.close()
            return OpenResult(null, "Не удалось захватить ADB USB-интерфейс.")
        }
        return OpenResult(
            connection,
            "ADB USB-интерфейс успешно открыт.\nIN endpoint: ${input.address}; OUT endpoint: ${output.address}.\nUSB-канал готов к следующей реализации ADB-пакетов."
        )
    }
}
