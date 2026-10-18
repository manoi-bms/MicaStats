package com.kil0bit.micastats.display.net

import android.annotation.SuppressLint
import com.kil0bit.micastats.display.protocol.Protocol
import java.io.BufferedInputStream
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.OutputStreamWriter
import java.net.InetSocketAddress
import java.security.MessageDigest
import java.security.cert.X509Certificate
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

/**
 * Opens the TLS link to a PC. MicaStats uses its own self-signed certificate, so no authority
 * can vouch for it: the handshake accepts it and reports its SHA-256, and the caller checks that
 * fingerprint against the one pinned at pairing (trust on first use).
 */
class TlsOpener(private val connectTimeoutMs: Int = 5000, private val readTimeoutMs: Int = 15000) {

    fun open(host: String, port: Int): Link {
        var seen: X509Certificate? = null
        // Not a validation bypass: the fingerprint is checked against the pairing right after the
        // handshake, and no token is sent to a certificate this device did not pin.
        val trust = @SuppressLint("CustomX509TrustManager") object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<out X509Certificate>, authType: String) = throw UnsupportedOperationException()
            override fun checkServerTrusted(chain: Array<out X509Certificate>, authType: String) {
                seen = chain.firstOrNull()
            }
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        }
        val context = SSLContext.getInstance("TLS")
        context.init(null, arrayOf(trust), null)
        val socket = context.socketFactory.createSocket() as SSLSocket
        try {
            socket.connect(InetSocketAddress(host, port), connectTimeoutMs)
            socket.soTimeout = readTimeoutMs
            socket.startHandshake()
            val certificate = seen ?: throw java.io.IOException("No certificate")
            return Link(socket, fingerprint(certificate.encoded))
        } catch (e: Exception) {
            runCatching { socket.close() }
            throw if (e is java.io.IOException) e else java.io.IOException(e)
        }
    }

    companion object {
        /** Upper-case hex SHA-256, the same text MicaStats shows. */
        fun fingerprint(der: ByteArray): String =
            MessageDigest.getInstance("SHA-256").digest(der).joinToString("") { "%02X".format(it) }
    }
}

/** One open, verified-later TLS link with line reading and writing. */
class Link(private val socket: SSLSocket, val fingerprint: String) : AutoCloseable {
    private val input = BufferedInputStream(socket.inputStream)
    private val writer = OutputStreamWriter(socket.outputStream, Charsets.UTF_8)

    /** The next line, or null when the PC closed the link. A line longer than the protocol allows ends the link. */
    fun readLine(): String? {
        val line = ByteArrayOutputStream()
        while (true) {
            val b = input.read()
            if (b < 0) return if (line.size() == 0) null else line.toString(Charsets.UTF_8.name())
            if (b == NEWLINE) return line.toString(Charsets.UTF_8.name()).trimEnd(CARRIAGE_RETURN)
            if (line.size() >= Protocol.MAX_LINE) throw IOException("Line too long")
            line.write(b)
        }
    }

    @Synchronized
    fun send(line: String) {
        writer.write(line)
        writer.flush()
    }

    /** Closes at once: a TLS close would otherwise wait for the PC to answer it, up to the read timeout. */
    override fun close() {
        runCatching { socket.soTimeout = 1 }
        runCatching { socket.setSoLinger(true, 0) }
        runCatching { socket.close() }
    }

    private companion object {
        const val NEWLINE = 10
        const val CARRIAGE_RETURN = '\u000D'
    }
}
