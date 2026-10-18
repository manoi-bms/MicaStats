package com.kil0bit.micastats.display.net

import com.kil0bit.micastats.display.protocol.Protocol
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.BufferedReader
import java.io.InputStreamReader
import java.io.OutputStreamWriter
import java.net.InetAddress
import java.security.KeyStore
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket
import javax.net.ssl.SSLSocket
import kotlin.concurrent.thread

class DisplayConnectionTest {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val store = MemoryCredentialStore("dev-1")
    private val servers = mutableListOf<FakePc>()

    @After
    fun tearDown() {
        scope.cancel()
        servers.forEach { it.close() }
    }

    /** A MicaStats stand-in: real TLS with the test certificate, scripted by each test. */
    class FakePc(port: Int = 0, private val handshakeDelayMs: Long = 0, keystore: String = "test-server.p12") : AutoCloseable {
        private val server: SSLServerSocket
        val peers = LinkedBlockingQueue<Peer>()
        private val all = java.util.Collections.synchronizedList(mutableListOf<Peer>())
        val port: Int get() = server.localPort

        init {
            val keys = KeyStore.getInstance("PKCS12")
            javaClass.classLoader!!.getResourceAsStream(keystore)!!.use { keys.load(it, "testpass".toCharArray()) }
            val factory = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm())
            factory.init(keys, "testpass".toCharArray())
            val context = SSLContext.getInstance("TLS")
            context.init(factory.keyManagers, null, null)
            server = context.serverSocketFactory.createServerSocket(port, 4, InetAddress.getLoopbackAddress()) as SSLServerSocket
            server.reuseAddress = true
            thread(isDaemon = true) {
                while (!server.isClosed) {
                    val socket = runCatching { server.accept() as SSLSocket }.getOrNull() ?: break
                    // Like MicaStats, answer the handshake at once, before anything is read.
                    thread(isDaemon = true) {
                        if (handshakeDelayMs > 0) Thread.sleep(handshakeDelayMs)
                        runCatching { socket.startHandshake() }
                    }
                    val peer = Peer(socket)
                    all.add(peer)
                    peers.add(peer)
                }
            }
        }

        fun next(): Peer = peers.poll(10, TimeUnit.SECONDS) ?: error("no connection")

        override fun close() {
            server.close()
            synchronized(all) { all.forEach { it.close() } }
        }
    }

    class Peer(private val socket: SSLSocket) : AutoCloseable {
        init {
            socket.soTimeout = 10_000 // a test that waits for a message that never comes fails, never hangs
        }

        private val reader = BufferedReader(InputStreamReader(socket.inputStream, Charsets.UTF_8))
        private val writer = OutputStreamWriter(socket.outputStream, Charsets.UTF_8)

        fun read(): JsonObject = Json.parseToJsonElement(reader.readLine() ?: error("closed")).jsonObject

        fun send(json: String) {
            writer.write(json + "\n")
            writer.flush()
        }

        fun welcome() {
            send("""{"type":"welcome","v":1,"pcId":"pc-1","pcName":"Laptop"}""")
            send("""{"type":"history","samples":[]}""")
        }

        fun snapshot() = send(javaClass.classLoader!!.getResource("snapshot-v1.json")!!.readText().trim())

        override fun close() = socket.close()
    }

    private fun pc(port: Int = 0, handshakeDelayMs: Long = 0) = FakePc(port, handshakeDelayMs).also { servers.add(it) }

    private fun connection(staleAfterMs: Long = 3000, opener: TlsOpener = TlsOpener()) = DisplayConnection(
        scope, opener, store, deviceName = "OPPO A31", wantsProcesses = false,
        staleAfterMs = staleAfterMs, backoffMs = listOf(100, 200, 400))

    /** Pairs [connection] with the fake PC and returns the live peer. */
    private suspend fun pairLive(pc: FakePc, connection: DisplayConnection, port: Int = pc.port): Peer {
        connection.connect(target(port))
        val peer = pc.next()
        peer.read()
        peer.send("""{"type":"pairing","state":"enter-code"}""")
        withTimeout(5000) { connection.state.first { it is ConnectionState.EnterCode } }
        connection.submitCode("000000")
        peer.read()
        peer.send("""{"type":"paired","token":"t"}""")
        return peer
    }

    private fun target(port: Int, pcId: String? = null) = PcTarget("Laptop", "127.0.0.1", port, Via.Wifi, pcId)

    @Test
    fun pairing_flow_reaches_live() = runBlocking<Unit> {
        val pc = pc()
        val connection = connection()
        connection.connect(target(pc.port))
        val peer = pc.next()
        val hello = peer.read()
        assertEquals("hello", hello["type"]!!.jsonPrimitive.content)
        assertNull(hello["token"])

        peer.send("""{"type":"pairing","state":"waiting"}""")
        withTimeout(5000) { connection.state.first { it is ConnectionState.WaitingForOwner } }
        peer.send("""{"type":"pairing","state":"enter-code"}""")
        val entering = withTimeout(5000) { connection.state.first { it is ConnectionState.EnterCode } } as ConnectionState.EnterCode
        // The check code the owner compares with the one on the PC's notice.
        assertEquals(19, entering.check.length)
        connection.submitCode("123456")
        assertEquals("123456", peer.read()["code"]!!.jsonPrimitive.content)
        peer.send("""{"type":"paired","token":"secret-token"}""")
        peer.welcome()
        peer.snapshot()

        withTimeout(5000) { connection.state.first { it is ConnectionState.Live } }
        withTimeout(5000) { connection.snapshot.first { it != null } }
        val saved = store.byPcId("pc-1")
        assertNotNull(saved)
        assertEquals("secret-token", saved!!.token)
        assertEquals(64, saved.fingerprint.length)
    }

    @Test
    fun known_pc_gets_the_saved_token() = runBlocking<Unit> {
        val pc = pc()
        val first = connection()
        first.connect(target(pc.port))
        val peer = pc.next()
        peer.read()
        peer.send("""{"type":"pairing","state":"enter-code"}""")
        withTimeout(5000) { first.state.first { it is ConnectionState.EnterCode } }
        first.submitCode("000000")
        peer.read()
        peer.send("""{"type":"paired","token":"secret-token"}""")
        peer.welcome()
        withTimeout(5000) { first.state.first { it is ConnectionState.Live } }
        first.disconnect()

        val second = connection()
        second.connect(target(pc.port, pcId = "pc-1"))
        assertEquals("secret-token", pc.next().read()["token"]!!.jsonPrimitive.content)
    }

    @Test
    fun changed_certificate_for_a_known_pc_fails() = runBlocking<Unit> {
        store.save(SavedPc("pc-1", "Laptop", "AA".repeat(32), "secret-token", "127.0.0.1", 1))
        val pc = pc()
        val connection = connection()

        connection.connect(target(pc.port, pcId = "pc-1"))

        val failed = withTimeout(5000) { connection.state.first { it is ConnectionState.Failed } } as ConnectionState.Failed
        assertEquals(FailReason.IdentityChanged, failed.reason)
    }

    @Test
    fun reconnects_with_backoff_after_server_restart() = runBlocking<Unit> {
        var pc = pc()
        val port = pc.port
        val connection = connection()
        connection.connect(target(port))
        // Unknown fingerprint: the first session pairs; restart afterwards.
        val peer = pc.next()
        peer.read()
        peer.send("""{"type":"pairing","state":"enter-code"}""")
        withTimeout(5000) { connection.state.first { it is ConnectionState.EnterCode } }
        connection.submitCode("000000")
        peer.read()
        peer.send("""{"type":"paired","token":"t2"}""")
        peer.welcome()
        withTimeout(5000) { connection.state.first { it is ConnectionState.Live } }

        pc.close()
        withTimeout(5000) { connection.state.first { it is ConnectionState.Reconnecting } }
        pc = pc(port)
        val again = pc.next()
        assertEquals("t2", again.read()["token"]!!.jsonPrimitive.content)
        again.welcome()
        withTimeout(5000) { connection.state.first { it is ConnectionState.Live } }
    }

    @Test
    fun stale_after_no_snapshot_for_a_while() = runBlocking<Unit> {
        val pc = pc()
        val connection = connection(staleAfterMs = 300)
        connection.connect(target(pc.port))
        val peer = pc.next()
        peer.read()
        peer.send("""{"type":"pairing","state":"enter-code"}""")
        withTimeout(5000) { connection.state.first { it is ConnectionState.EnterCode } }
        connection.submitCode("000000")
        peer.read()
        peer.send("""{"type":"paired","token":"t"}""")
        peer.welcome()
        peer.snapshot()
        withTimeout(5000) { connection.stale.first { !it } }

        assertTrue(withTimeout(5000) { connection.stale.first { it } })
        peer.snapshot()
        withTimeout(5000) { connection.stale.first { !it } }
    }

    @Test
    fun paired_without_sending_a_code_is_ignored() = runBlocking<Unit> {
        val pc = pc()
        val connection = connection()
        connection.connect(target(pc.port))
        val peer = pc.next()
        peer.read()

        peer.send("""{"type":"paired","token":"forced"}""")
        peer.welcome()

        withTimeout(5000) { connection.state.first { it is ConnectionState.Reconnecting } }
        assertNull(store.byPcId("pc-1"))
    }

    @Test
    fun welcome_as_a_saved_pc_with_another_certificate_is_refused() = runBlocking<Unit> {
        store.save(SavedPc("pc-1", "Laptop", "AA".repeat(32), "secret-token", "10.0.0.9", 47615))
        val pc = pc()
        val connection = connection()
        connection.connect(target(pc.port))
        val peer = pc.next()
        peer.read()
        peer.send("""{"type":"pairing","state":"enter-code"}""")
        withTimeout(5000) { connection.state.first { it is ConnectionState.EnterCode } }
        connection.submitCode("000000")
        peer.read()
        peer.send("""{"type":"paired","token":"impostor"}""")
        peer.welcome()

        val failed = withTimeout(5000) { connection.state.first { it is ConnectionState.Failed } } as ConnectionState.Failed
        assertEquals(FailReason.IdentityChanged, failed.reason)
        assertEquals("secret-token", store.byPcId("pc-1")!!.token)
    }

    @Test
    fun saved_address_with_another_certificate_fails_without_a_discovery_id() = runBlocking<Unit> {
        val pc = pc()
        store.save(SavedPc("pc-1", "Laptop", "AA".repeat(32), "secret-token", "127.0.0.1", pc.port))
        val connection = connection()

        connection.connect(target(pc.port))

        val failed = withTimeout(5000) { connection.state.first { it is ConnectionState.Failed } } as ConnectionState.Failed
        assertEquals(FailReason.IdentityChanged, failed.reason)
    }

    @Test
    fun overlong_line_drops_the_link() = runBlocking<Unit> {
        val pc = pc()
        val connection = connection()
        connection.connect(target(pc.port))
        val peer = pc.next()
        peer.read()
        peer.send("""{"type":"pairing","state":"waiting"}""")
        withTimeout(5000) { connection.state.first { it is ConnectionState.WaitingForOwner } }
        peer.send("x".repeat(Protocol.MAX_LINE + 10))

        withTimeout(5000) { connection.state.first { it is ConnectionState.Reconnecting } }
    }

    @Test
    fun history_arrives_in_chunks_and_a_welcome_starts_it_afresh() = runBlocking<Unit> {
        val pc = pc()
        val connection = connection()
        val peer = pairLive(pc, connection)
        val sample = javaClass.classLoader!!.getResource("snapshot-v1.json")!!.readText().trim().removePrefix("""{"type":"snapshot",""")
        val twenty = (1..20).joinToString(",") { "{$sample" }
        peer.send("""{"type":"welcome","v":1,"pcId":"pc-1","pcName":"Laptop"}""")
        peer.send("""{"type":"history","samples":[$twenty]}""")
        peer.send("""{"type":"history","samples":[$twenty]}""")

        withTimeout(5000) { connection.history.first { it.size == 40 } }
        peer.send("""{"type":"welcome","v":1,"pcId":"pc-1","pcName":"Laptop"}""")
        withTimeout(5000) { connection.history.first { it.isEmpty() } }
    }

    @Test
    fun a_slow_old_attempt_does_not_take_over_the_new_link() = runBlocking<Unit> {
        // The first PC answers its handshake late, after the owner already chose another PC.
        val slow = pc(handshakeDelayMs = 1000)
        val pc = pc()
        val connection = connection()
        connection.connect(target(slow.port))
        delay(100)
        connection.connect(target(pc.port))
        val peer = pc.next()
        peer.read()
        delay(1500) // the old attempt's handshake completes meanwhile

        peer.send("""{"type":"pairing","state":"enter-code"}""")
        withTimeout(5000) { connection.state.first { it is ConnectionState.EnterCode } }
        connection.submitCode("000000")

        assertEquals("000000", peer.read()["code"]!!.jsonPrimitive.content)
    }

    @Test
    fun choosing_another_pc_clears_the_old_readings() = runBlocking<Unit> {
        val pc = pc()
        val connection = connection()
        val peer = pairLive(pc, connection)
        peer.welcome()
        peer.snapshot()
        withTimeout(5000) { connection.snapshot.first { it != null } }

        connection.connect(PcTarget("Desk", "127.0.0.1", 1, Via.Wifi, "pc-2"))

        assertNull(connection.snapshot.value)
        assertTrue(connection.history.value.isEmpty())
    }

    @Test
    fun a_rediscovered_address_with_another_certificate_falls_back_to_the_saved_one() = runBlocking<Unit> {
        val pc = pc()
        val first = connection()
        val peer = pairLive(pc, first)
        peer.welcome()
        withTimeout(5000) { first.state.first { it is ConnectionState.Live } }
        first.disconnect()
        val saved = target(pc.port, pcId = "pc-1")
        // Someone answers discovery for pc-1 from another address, with another certificate.
        val impostor = FakePc(keystore = "test-impostor.p12").also { servers.add(it) }

        val connection = connection()
        connection.connect(saved.copy(port = impostor.port, fallback = saved))

        val back = pc.next()
        back.read()
        back.welcome()
        val live = withTimeout(5000) { connection.state.first { it is ConnectionState.Live } } as ConnectionState.Live
        assertEquals(pc.port, live.target.port)
    }

    @Test
    fun hello_line_is_what_the_pc_expects() {
        val json = Json.parseToJsonElement(Protocol.hello("dev-1", "OPPO A31", null, false)).jsonObject
        assertEquals("dev-1", json["deviceId"]!!.jsonPrimitive.content)
        assertEquals("OPPO A31", json["deviceName"]!!.jsonPrimitive.content)
    }
}
