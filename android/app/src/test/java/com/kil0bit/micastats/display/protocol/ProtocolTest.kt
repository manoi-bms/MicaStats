package com.kil0bit.micastats.display.protocol

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ProtocolTest {
    private fun fixture(name: String): String =
        javaClass.classLoader!!.getResource(name)!!.readText().trim()

    @Test
    fun decodes_snapshot_with_missing_fields() {
        // Written by MicaStats' own encoder (RemoteDisplayProtocolTests pins it on the Windows side).
        val message = Protocol.decode(fixture("snapshot-v1.json"))

        assertTrue(message is Incoming.SnapshotMsg)
        val snapshot = (message as Incoming.SnapshotMsg).snapshot
        assertEquals(42.0, snapshot.cpu.usage, 0.0)
        assertNull(snapshot.cpu.tempC)
        assertNull(snapshot.battery)
        assertNull(snapshot.disk)
        assertEquals("Radeon", snapshot.gpu.name)
        assertEquals(16.0, snapshot.ram.totalGb, 0.0)
    }

    @Test
    fun decodes_panel_details() {
        val line = """{"type":"snapshot","t":1,"cpu":{"usage":24,"system":5.4,"cores":[10,81],"name":"AMD Ryzen AI 9"},""" +
            """"gpu":{"usage":2,"name":""},"ram":{"pct":63,"usedGb":40,"totalGb":64,"commitPct":48.2,"cachedGb":9},""" +
            """"net":{"downBps":0,"upBps":0,"adapter":""},"sensors":[],"hot":[],"uptimeS":4320}"""

        val snapshot = (Protocol.decode(line) as Incoming.SnapshotMsg).snapshot

        assertEquals(5.4, snapshot.cpu.system!!, 0.0)
        assertEquals(listOf(10.0, 81.0), snapshot.cpu.cores)
        assertEquals("AMD Ryzen AI 9", snapshot.cpu.name)
        assertEquals(48.2, snapshot.ram.commitPct!!, 0.0)
        assertEquals(9.0, snapshot.ram.cachedGb!!, 0.0)
        assertEquals(4320L, snapshot.uptimeS)
    }

    @Test
    fun encodes_hello_with_token_and_wants() {
        val line = Protocol.hello("dev-1", "OPPO A31", token = "tok", wantsProcesses = true)
        assertTrue(line.endsWith("\n"))
        val json = Json.parseToJsonElement(line).jsonObject

        assertEquals("hello", json["type"]!!.jsonPrimitive.content)
        assertEquals(1, json["v"]!!.jsonPrimitive.int)
        assertEquals("tok", json["token"]!!.jsonPrimitive.content)
        assertEquals("processes", json["wants"]!!.jsonArray[0].jsonPrimitive.content)

        val anonymous = Json.parseToJsonElement(Protocol.hello("dev-1", "OPPO A31", null, false)) as JsonObject
        assertFalse(anonymous.containsKey("token"))
        assertFalse(anonymous.containsKey("wants"))
    }

    @Test
    fun decodes_pairing_states_and_ignores_unknown_types() {
        val wrong = Protocol.decode("""{"type":"pairing","state":"wrong-code","attemptsLeft":4}""")
        assertEquals(Incoming.Pairing("wrong-code", 4), wrong)
        assertEquals(Incoming.Unknown, Protocol.decode("""{"type":"future-thing","x":1}"""))
        assertNull(Protocol.decode("not json"))
        assertNull(Protocol.decode("""["type"]"""))
    }

    @Test
    fun decodes_probe_reply() {
        val here = Protocol.decode("""{"type":"here","v":1,"pcId":"pc-1","pcName":"Laptop","port":47615}""")
        assertEquals(Incoming.Here("pc-1", "Laptop", 47615), here)
    }
}
