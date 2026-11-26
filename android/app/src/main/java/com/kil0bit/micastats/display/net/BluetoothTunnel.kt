package com.kil0bit.micastats.display.net

import android.Manifest
import android.annotation.SuppressLint
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothClass
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothSocket
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import com.kil0bit.micastats.display.protocol.Protocol
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread

/**
 * Bridges an Android Bluetooth RFCOMM socket to a local loopback TCP socket so [TlsOpener] can
 * negotiate standard TLS 1.2/1.3 + SHA-256 certificate pinning over Bluetooth identically to USB and Wi-Fi.
 */
object BluetoothTunnel {
    const val HOST_PREFIX = "bt://"
    private val SERVICE_UUID: UUID = UUID.fromString(Protocol.BLUETOOTH_UUID)

    fun isBluetoothHost(host: String): Boolean = host.startsWith(HOST_PREFIX, ignoreCase = true)

    fun hostFor(macAddress: String): String = "$HOST_PREFIX${macAddress.trim().uppercase()}"

    fun macFromHost(host: String): String = host.substring(HOST_PREFIX.length).trim().uppercase()

    fun hasConnectPermission(context: Context): Boolean {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.S) return true
        return context.checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED
    }

    /**
     * Bonded Bluetooth devices that could plausibly be a Windows PC (excluding headphones, speakers,
     * watches, mice/keyboards, printers, and medical/toy peripherals so audio gear is never disturbed).
     */
    @SuppressLint("MissingPermission")
    fun bondedPcCandidates(context: Context): List<Pair<String, String>> {
        if (!hasConnectPermission(context)) return emptyList()
        val adapter = (context.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager)?.adapter ?: return emptyList()
        if (!adapter.isEnabled) return emptyList()
        val bonded = runCatching { adapter.bondedDevices }.getOrNull().orEmpty()
        return bonded
            .filter { isPlausibleComputer(it) }
            .map { device ->
                val address = device.address
                val label = runCatching { device.name }.getOrNull().orEmpty().ifBlank { address }
                address to label
            }
    }

    @SuppressLint("MissingPermission")
    private fun isPlausibleComputer(device: BluetoothDevice): Boolean {
        val major = runCatching { device.bluetoothClass?.majorDeviceClass }.getOrNull() ?: return true
        return when (major) {
            BluetoothClass.Device.Major.AUDIO_VIDEO,
            BluetoothClass.Device.Major.WEARABLE,
            BluetoothClass.Device.Major.PERIPHERAL,
            BluetoothClass.Device.Major.IMAGING,
            BluetoothClass.Device.Major.TOY,
            BluetoothClass.Device.Major.HEALTH -> false
            else -> true
        }
    }

    @SuppressLint("MissingPermission")
    fun openBridgedSocket(context: Context?, btHost: String, connectTimeoutMs: Int): Socket {
        if (context != null && !hasConnectPermission(context)) {
            throw IOException("Bluetooth permission not granted")
        }
        val adapter: BluetoothAdapter = (context?.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager)?.adapter
            ?: BluetoothAdapter.getDefaultAdapter()
            ?: throw IOException("Bluetooth unavailable")
        if (!adapter.isEnabled) throw IOException("Bluetooth is turned off")

        val mac = macFromHost(btHost)
        val device = runCatching { adapter.getRemoteDevice(mac) }.getOrElse { throw IOException("Invalid Bluetooth address: $mac", it) }
        runCatching { if (adapter.isDiscovering) adapter.cancelDiscovery() }

        val btSocket = connectRfcommWithTimeout(device, connectTimeoutMs)
        try {
            val loopback = InetAddress.getByName("127.0.0.1")
            ServerSocket(0, 1, loopback).use { listener ->
                listener.soTimeout = connectTimeoutMs.coerceAtLeast(1000)
                val clientSide = Socket()
                var accepted: Socket? = null
                val acceptThread = thread(isDaemon = true, name = "micastats-bt-accept") {
                    accepted = runCatching { listener.accept() }.getOrNull()
                }
                clientSide.connect(listener.localSocketAddress, connectTimeoutMs.coerceAtLeast(1000))
                acceptThread.join(1500)
                val bridgeSide = accepted ?: run {
                    runCatching { clientSide.close() }
                    throw IOException("Could not bridge Bluetooth socket")
                }

                pump(btSocket.inputStream, bridgeSide.outputStream, btSocket, bridgeSide, "micastats-bt-rx")
                pump(bridgeSide.inputStream, btSocket.outputStream, btSocket, bridgeSide, "micastats-bt-tx")
                return clientSide
            }
        } catch (e: Exception) {
            runCatching { btSocket.close() }
            throw if (e is IOException) e else IOException(e)
        }
    }

    @SuppressLint("MissingPermission")
    private fun connectRfcommWithTimeout(device: BluetoothDevice, timeoutMs: Int): BluetoothSocket {
        val factories = listOf<(BluetoothDevice) -> BluetoothSocket>(
            { it.createRfcommSocketToServiceRecord(SERVICE_UUID) },
            { it.createInsecureRfcommSocketToServiceRecord(SERVICE_UUID) },
        )
        var lastError: IOException? = null
        for (factory in factories) {
            val socket = runCatching { factory(device) }.getOrElse {
                lastError = it as? IOException ?: IOException(it)
                continue
            }
            val watchdog = Executors.newSingleThreadScheduledExecutor { r ->
                Thread(r, "micastats-bt-timeout").apply { isDaemon = true }
            }
            val killer = watchdog.schedule({ runCatching { socket.close() } }, timeoutMs.toLong().coerceAtLeast(800L), TimeUnit.MILLISECONDS)
            try {
                socket.connect()
                killer.cancel(false)
                watchdog.shutdownNow()
                return socket
            } catch (e: Exception) {
                killer.cancel(false)
                watchdog.shutdownNow()
                runCatching { socket.close() }
                lastError = e as? IOException ?: IOException(e)
            }
        }
        throw lastError ?: IOException("Bluetooth RFCOMM connection failed")
    }

    private fun pump(input: InputStream, output: OutputStream, bt: BluetoothSocket, local: Socket, threadName: String) {
        thread(isDaemon = true, name = threadName) {
            val buffer = ByteArray(8192)
            try {
                while (true) {
                    val read = input.read(buffer)
                    if (read <= 0) break
                    output.write(buffer, 0, read)
                    output.flush()
                }
            } catch (_: IOException) {
            } finally {
                runCatching { bt.close() }
                runCatching { local.close() }
            }
        }
    }
}
