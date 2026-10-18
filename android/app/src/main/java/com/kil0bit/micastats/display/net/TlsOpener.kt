package com.kil0bit.micastats.display.net

import java.io.BufferedReader
import java.io.InputStreamReader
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
        val trust = object : X509TrustManager {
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
    private val reader = BufferedReader(InputStreamReader(socket.inputStream, Charsets.UTF_8))
    private val writer = OutputStreamWriter(socket.outputStream, Charsets.UTF_8)

    /** The next line, or null when the PC closed the link. */
    fun readLine(): String? = reader.readLine()

    @Synchronized
    fun send(line: String) {
        writer.write(line)
        writer.flush()
    }

    override fun close() {
        runCatching { socket.close() }
    }
}
