package com.kil0bit.micastats.display.net

/** A PC this device paired with: its pinned certificate, token, and remembered channel addresses. */
data class SavedPc(
    val pcId: String,
    val pcName: String,
    val fingerprint: String,
    val token: String,
    val lastHost: String,
    val lastPort: Int,
    val lanHost: String? = null,
    val lanPort: Int? = null,
    val btHost: String? = null,
)

/** Where pairings live. The Android one keeps tokens encrypted with a Keystore key. */
interface CredentialStore {
    fun deviceId(): String
    fun byFingerprint(fingerprint: String): SavedPc?
    fun byPcId(pcId: String): SavedPc?
    /** The pairing last reached at this address, so a typed or USB address is checked too. */
    fun byAddress(host: String, port: Int): SavedPc?
    fun allSaved(): List<SavedPc> = listOfNotNull(last())
    fun last(): SavedPc?
    fun save(pc: SavedPc)
    fun forget(pcId: String)
}

class MemoryCredentialStore(private val id: String) : CredentialStore {
    private val pcs = linkedMapOf<String, SavedPc>()
    private var lastId: String? = null

    override fun deviceId() = id
    @Synchronized override fun byFingerprint(fingerprint: String) = pcs.values.firstOrNull { it.fingerprint == fingerprint }
    @Synchronized override fun byPcId(pcId: String) = pcs[pcId]
    @Synchronized override fun byAddress(host: String, port: Int) = pcs.values.firstOrNull {
        (it.lastHost == host && it.lastPort == port) ||
            (it.lanHost == host && it.lanPort == port) ||
            (it.btHost != null && it.btHost.equals(host, ignoreCase = true))
    }
    @Synchronized override fun allSaved(): List<SavedPc> = pcs.values.toList()
    @Synchronized override fun last() = lastId?.let { pcs[it] }
    @Synchronized override fun save(pc: SavedPc) {
        pcs[pc.pcId] = pc
        lastId = pc.pcId
    }
    @Synchronized override fun forget(pcId: String) {
        pcs.remove(pcId)
        if (lastId == pcId) lastId = null
    }
}
