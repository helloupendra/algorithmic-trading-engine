package com.openfno.widget

import android.content.Context
import android.content.SharedPreferences
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.security.KeyStore
import java.time.Instant
import java.util.Base64
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** The last good answer and when it arrived. */
data class Snapshot(val quotes: Quotes, val fetchedAt: Instant)

enum class Failure { REJECTED, UNREACHABLE, BAD_DATA }

/** Everything the app keeps: the widget key (encrypted), the last good answer, the last failure. */
class Store(context: Context) {
    private val prefs = context.getSharedPreferences("openfno-widget", Context.MODE_PRIVATE)
    private val secret = Secret(prefs)

    var key: String?
        get() = secret.read()
        set(value) = secret.write(value)

    /** Debug builds only: the mock answer to show instead of the server ("open", "evening", ...). */
    var mock: String?
        get() = if (BuildConfig.DEBUG) prefs.getString(MOCK, null) else null
        set(value) {
            prefs.edit().putString(MOCK, value).commit()
        }

    val hasSource: Boolean get() = mock != null || key != null

    val failure: Failure?
        get() = prefs.getString(FAILURE, null)?.let { name -> Failure.entries.firstOrNull { it.name == name } }

    val failedAt: Instant?
        get() = prefs.getLong(FAILED_AT, 0).takeIf { it > 0 }?.let(Instant::ofEpochMilli)

    fun last(): Snapshot? {
        val body = prefs.getString(BODY, null) ?: return null
        val quotes = runCatching { Quotes.parse(body) }.getOrNull() ?: return null
        return Snapshot(quotes, Instant.ofEpochMilli(prefs.getLong(FETCHED_AT, 0)))
    }

    // commit(), not apply(): a refresh job's process may be gone right after it finishes.

    fun saveGood(body: String, at: Instant) {
        prefs.edit().putString(BODY, body).putLong(FETCHED_AT, at.toEpochMilli())
            .remove(FAILURE).remove(FAILED_AT).commit()
    }

    fun saveFailure(failure: Failure, at: Instant) {
        prefs.edit().putString(FAILURE, failure.name).putLong(FAILED_AT, at.toEpochMilli()).commit()
    }

    /** The key or the mock changed, so the cached answer may not belong to it any more. */
    fun forget() {
        prefs.edit().remove(BODY).remove(FETCHED_AT).remove(FAILURE).remove(FAILED_AT).commit()
    }

    private companion object {
        const val BODY = "body"
        const val FETCHED_AT = "fetchedAt"
        const val FAILURE = "failure"
        const val FAILED_AT = "failedAt"
        const val MOCK = "mock"
    }
}

/**
 * AES-GCM under a key generated inside the Android Keystore: the key material never leaves it,
 * and only the IV and ciphertext reach the preferences file.
 */
private class Secret(private val prefs: SharedPreferences) {
    fun read(): String? {
        val stored = prefs.getString(CIPHERTEXT, null) ?: return null
        // A restored or migrated phone has the ciphertext but not the Keystore key: treat it as no key.
        return runCatching {
            val (iv, data) = stored.split(':').map { Base64.getDecoder().decode(it) }
            val cipher = Cipher.getInstance(TRANSFORM)
            cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, iv))
            String(cipher.doFinal(data), Charsets.UTF_8)
        }.getOrNull()
    }

    fun write(value: String?) {
        if (value == null) {
            prefs.edit().remove(CIPHERTEXT).commit()
            return
        }
        val cipher = Cipher.getInstance(TRANSFORM)
        cipher.init(Cipher.ENCRYPT_MODE, key())
        val data = cipher.doFinal(value.toByteArray(Charsets.UTF_8))
        val encoded = listOf(cipher.iv, data).joinToString(":") { Base64.getEncoder().encodeToString(it) }
        prefs.edit().putString(CIPHERTEXT, encoded).commit()
    }

    private fun key(): SecretKey {
        val keystore = KeyStore.getInstance(PROVIDER).apply { load(null) }
        (keystore.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        val spec = KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .build()
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, PROVIDER).apply { init(spec) }.generateKey()
    }

    private companion object {
        const val CIPHERTEXT = "widgetKey"
        const val PROVIDER = "AndroidKeyStore"
        const val ALIAS = "openfno-widget-key"
        const val TRANSFORM = "AES/GCM/NoPadding"
    }
}
