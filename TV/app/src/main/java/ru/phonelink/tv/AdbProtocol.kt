package ru.phonelink.tv

import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * ADB wire packet framing (24-byte little-endian header).
 *
 * This codec only frames/parses ADB messages. Authentication, stream
 * negotiation and scrcpy startup are implemented by higher layers.
 */
internal object AdbProtocol {
    const val HEADER_SIZE = 24
    const val VERSION = 0x01000001
    const val MAX_DATA = 1024 * 1024

    const val CNXN = 0x4e584e43
    const val AUTH = 0x48545541
    const val OPEN = 0x4e45504f
    const val OKAY = 0x59414b4f
    const val CLSE = 0x45534c43
    const val WRTE = 0x45545257

    data class Packet(
        val command: Int,
        val arg0: Int,
        val arg1: Int,
        val payload: ByteArray = ByteArray(0)
    )

    fun encode(packet: Packet): ByteArray {
        require(packet.payload.size <= MAX_DATA) { "ADB payload is too large" }
        val out = ByteBuffer.allocate(HEADER_SIZE + packet.payload.size)
            .order(ByteOrder.LITTLE_ENDIAN)
        out.putInt(packet.command)
        out.putInt(packet.arg0)
        out.putInt(packet.arg1)
        out.putInt(packet.payload.size)
        out.putInt(checksum(packet.payload))
        out.putInt(packet.command.inv())
        out.put(packet.payload)
        return out.array()
    }

    fun decodeHeader(header: ByteArray): Header {
        require(header.size == HEADER_SIZE) { "ADB header must be 24 bytes" }
        val input = ByteBuffer.wrap(header).order(ByteOrder.LITTLE_ENDIAN)
        val command = input.int
        val arg0 = input.int
        val arg1 = input.int
        val length = input.int
        val sum = input.int
        val magic = input.int
        require(magic == command.inv()) { "Invalid ADB magic" }
        require(length in 0..MAX_DATA) { "Invalid ADB payload length: $length" }
        return Header(command, arg0, arg1, length, sum)
    }

    fun decodePayload(header: Header, payload: ByteArray): Packet {
        require(payload.size == header.dataLength) { "ADB payload length mismatch" }
        require(checksum(payload) == header.dataChecksum) { "ADB payload checksum mismatch" }
        return Packet(header.command, header.arg0, header.arg1, payload)
    }

    private fun checksum(data: ByteArray): Int {
        var sum = 0
        for (byte in data) sum += byte.toInt() and 0xff
        return sum
    }

    data class Header(
        val command: Int,
        val arg0: Int,
        val arg1: Int,
        val dataLength: Int,
        val dataChecksum: Int
    )
}
