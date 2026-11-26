package com.kil0bit.micastats.display.net

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import kotlinx.serialization.Serializable
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.Json
import java.security.KeyStore
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Pairings kept in app preferences. Each token is encrypted with an AES key that lives in the
 * Android Keystore and never leaves it, so a copied preferences file pairs nothing.
 */
class KeystoreCredentialStore(context: Context) : CredentialStore {
    @Serializable
    private data class Stored(
        val pcId: String,
        val pcName: String,
        val fingerprint: String,
        val token: String,
        val iv: String,
        val lastHost: String,
        val lastPort: Int,
        val lanHost: String? = null,
        val lanPort: Int? = null,
        val btHost: String? = null,
    )

    private val prefs = context.getSharedPreferences("pairings", Context.MODE_PRIVATE)
    private val json = Json { ignoreUnknownKeys = true }
    private val serializer = ListSerializer(Stored.serializer())

    @Synchronized
    override fun deviceId(): String = prefs.getString("deviceId", null)
        ?: UUID.randomUUID().toString().replace("-", "").also { prefs.edit().putString("deviceId", it).apply() }

    override fun byFingerprint(fingerprint: String) = all().firstOrNull { it.fingerprint == fingerprint }
    override fun byPcId(pcId: String) = all().firstOrNull { it.pcId == pcId }
    override fun byAddress(host: String, port: Int) = all().firstOrNull {
        (it.lastHost == host && it.lastPort == port) ||
            (it.lanHost == host && it.lanPort == port) ||
            (it.btHost != null && it.btHost.equals(host, ignoreCase = true))
    }
    override fun allSaved(): List<SavedPc> = all()
    override fun last(): SavedPc? = prefs.getString("last", null)?.let { byPcId(it) }

    @Synchronized
    override fun save(pc: SavedPc) {
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, key())
        val sealed = cipher.doFinal(pc.token.toByteArray(Charsets.UTF_8))
        val entry = Stored(
            pc.pcId, pc.pcName, pc.fingerprint, b64(sealed), b64(cipher.iv),
            pc.lastHost, pc.lastPort, pc.lanHost, pc.lanPort, pc.btHost,
        )
        write(stored().filter { it.pcId != pc.pcId } + entry)
        prefs.edit().putString("last", pc.pcId).apply()
    }

    @Synchronized
    override fun forget(pcId: String) {
        write(stored().filter { it.pcId != pcId })
        if (prefs.getString("last", null) == pcId) prefs.edit().remove("last").apply()
    }

    private fun all(): List<SavedPc> = stored().mapNotNull { entry ->
        runCatching {
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, unb64(entry.iv)))
            val token = String(cipher.doFinal(unb64(entry.token)), Charsets.UTF_8)
            SavedPc(
                entry.pcId, entry.pcName, entry.fingerprint, token,
                entry.lastHost, entry.lastPort, entry.lanHost, entry.lanPort, entry.btHost,
            )
        }.getOrNull()
    }

    private fun stored(): List<Stored> =
        prefs.getString("pcs", null)?.let { runCatching { json.decodeFromString(serializer, it) }.getOrNull() } ?: emptyList()

    private fun write(list: List<Stored>) = prefs.edit().putString("pcs", json.encodeToString(serializer, list)).apply()

    private fun key(): SecretKey {
        val keyStore = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (keyStore.getEntry(ALIAS, null) as? KeyStore.SecretKeyEntry)?.let { return it.secretKey }
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        generator.init(KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .build())
        return generator.generateKey()
    }

    private fun b64(bytes: ByteArray) = Base64.encodeToString(bytes, Base64.NO_WRAP)
    private fun unb64(text: String) = Base64.decode(text, Base64.NO_WRAP)

    private companion object {
        const val ALIAS = "micastats-display-tokens"
        const val TRANSFORMATION = "AES/GCM/NoPadding"
    }
}
