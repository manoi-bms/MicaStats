package com.kil0bit.micastats.display.protocol

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.int
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.longOrNull
import kotlinx.serialization.json.put
import kotlinx.serialization.json.putJsonArray

/** One second of status from MicaStats. Unknown readings are null. Mirrors the PC's protocol v1. */
@Serializable
data class Snapshot(
    val t: Long,
    val cpu: Cpu,
    val gpu: Gpu,
    val ram: Ram,
    val net: Net,
    val disk: Disk? = null,
    val battery: Battery? = null,
    val sensors: List<Sensor> = emptyList(),
    val hot: List<String> = emptyList(),
    /** Seconds since Windows started; null from an older MicaStats. */
    val uptimeS: Long? = null,
)

/** [system] is the kernel-mode share of [usage]; [cores] each logical core's load (not sent in history). */
@Serializable data class Cpu(
    val usage: Double,
    val ghz: Double? = null,
    val tempC: Double? = null,
    val system: Double? = null,
    val cores: List<Double> = emptyList(),
    val name: String = "",
)
@Serializable data class Gpu(val usage: Double, val tempC: Double? = null, val vramGb: Double? = null, val name: String = "")
@Serializable data class Ram(val pct: Double, val usedGb: Double, val totalGb: Double, val commitPct: Double? = null, val cachedGb: Double? = null)
@Serializable data class Net(val downBps: Double, val upBps: Double, val adapter: String = "")
@Serializable data class Disk(val name: String, val activity: Double, val freeGb: Double)
@Serializable data class Battery(val pct: Int, val charging: Boolean, val minutesLeft: Int? = null)
@Serializable data class Sensor(val name: String, val value: Double, val unit: String)
@Serializable data class Proc(val name: String, val cpu: Double, val ramMb: Double)

/** What MicaStats can say. */
sealed interface Incoming {
    data class Welcome(val pcId: String, val pcName: String) : Incoming
    data class Pairing(val state: String, val attemptsLeft: Int? = null) : Incoming
    data class Paired(val token: String) : Incoming
    data class History(val samples: List<Snapshot>) : Incoming
    data class SnapshotMsg(val snapshot: Snapshot) : Incoming
    data class Alert(val label: String, val detail: String, val at: Long) : Incoming
    data class Processes(val top: List<Proc>) : Incoming
    data class Bye(val reason: String) : Incoming
    data class Here(val pcId: String, val pcName: String, val port: Int) : Incoming
    data object Unknown : Incoming
}

object Protocol {
    const val VERSION = 1
    const val PROBE = "MICASTATS?"
    const val DEFAULT_PORT = 47615
    const val MAX_LINE = 16384
    const val BLUETOOTH_UUID = "eb8cac5f-4761-5000-8000-00805f9b34fb"

    val json = Json { ignoreUnknownKeys = true; explicitNulls = false }

    /** Parses one line; null for anything that is not a JSON object with a string type. */
    fun decode(line: String): Incoming? {
        if (line.length > MAX_LINE) return null
        val obj = runCatching { json.parseToJsonElement(line) as? JsonObject }.getOrNull() ?: return null
        val type = (obj["type"] as? JsonPrimitive)?.takeIf { it.isString }?.content ?: return null
        return runCatching {
            when (type) {
                "welcome" -> Incoming.Welcome(obj.text("pcId"), obj.text("pcName"))
                "pairing" -> Incoming.Pairing(obj.text("state"), obj["attemptsLeft"]?.jsonPrimitive?.intOrNull)
                "paired" -> Incoming.Paired(obj.text("token"))
                "history" -> Incoming.History(json.decodeFromJsonElement(obj["samples"]!!))
                "snapshot" -> Incoming.SnapshotMsg(json.decodeFromJsonElement<Snapshot>(obj))
                "alert" -> Incoming.Alert(obj.text("label"), obj.text("detail"), obj["at"]?.jsonPrimitive?.longOrNull ?: 0)
                "processes" -> Incoming.Processes(json.decodeFromJsonElement(obj["top"]!!))
                "bye" -> Incoming.Bye(obj.text("reason"))
                "here" -> Incoming.Here(obj.text("pcId"), obj.text("pcName"), obj["port"]!!.jsonPrimitive.int)
                else -> Incoming.Unknown
            }
        }.getOrNull()
    }

    fun hello(deviceId: String, deviceName: String, token: String?, wantsProcesses: Boolean): String = line(buildJsonObject {
        put("type", "hello")
        put("v", VERSION)
        put("deviceId", deviceId)
        put("deviceName", deviceName)
        if (token != null) put("token", token)
        if (wantsProcesses) putJsonArray("wants") { add(JsonPrimitive("processes")) }
    })

    fun pair(code: String): String = line(buildJsonObject {
        put("type", "pair")
        put("code", code)
    })

    fun probe(): String = line(buildJsonObject {
        put("type", "probe")
        put("v", VERSION)
    })

    private fun line(obj: JsonObject) = obj.toString() + "\n"

    private fun JsonObject.text(name: String): String = this[name]?.jsonPrimitive?.contentOrNull ?: ""
}
