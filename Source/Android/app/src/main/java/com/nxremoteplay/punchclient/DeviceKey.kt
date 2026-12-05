package com.nxremoteplay.punchclient

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.math.BigInteger
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.PrivateKey
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec

// This phone's device key: one P-256 key pair made once in the Android Keystore (the private key
// cannot be read out), so a console can trust this phone without anyone copying its identity from
// the wire (same contract as the host's net/device_key.h and the NRO's DeviceKey.hpp). After the
// handshake, only when the host wrote ACK into response bytes 48..51, the phone sends
// [PACKET_TYPE][65-byte public key][64-byte signature r||s] over SHA-256(DOMAIN || challenge),
// where the challenge is response bytes 56..71.
object DeviceKey {
    const val ACK = 0x59454b44 // "DKEY"
    const val ACK_OFFSET = 48
    const val CHALLENGE_OFFSET = 56
    const val CHALLENGE_BYTES = 16
    const val PACKET_TYPE = 0x7b
    const val PACKET_SIZE = 1 + 65 + 64
    private const val DOMAIN = "NXRP-DEVKEY-1"
    private const val ALIAS = "nxremoteplay_device_key"

    fun message(challenge: ByteArray): ByteArray =
        DOMAIN.toByteArray(Charsets.US_ASCII) + challenge.copyOf(CHALLENGE_BYTES)

    // The key message for this challenge, or null when the Keystore cannot make or use the key.
    fun packet(challenge: ByteArray): ByteArray? =
        try {
            val (privateKey, publicKey) = keyPair()
            val signer = Signature.getInstance("SHA256withECDSA")
            signer.initSign(privateKey)
            signer.update(message(challenge))
            build(publicPoint(publicKey), rawSignature(signer.sign()))
        } catch (e: Exception) {
            null
        }

    fun build(publicPoint: ByteArray, signature: ByteArray): ByteArray {
        require(publicPoint.size == 65 && signature.size == 64)
        return byteArrayOf(PACKET_TYPE.toByte()) + publicPoint + signature
    }

    // 0x04 || X || Y, each 32 bytes.
    fun publicPoint(key: ECPublicKey): ByteArray =
        byteArrayOf(4) + fixed32(key.w.affineX) + fixed32(key.w.affineY)

    // Java signs as DER SEQUENCE { INTEGER r, INTEGER s }; the wire carries r || s, 32 bytes each.
    fun rawSignature(der: ByteArray): ByteArray {
        var at = 0
        require(der[at++].toInt() == 0x30)
        at += if (der[at].toInt() and 0x80 != 0) 1 + (der[at].toInt() and 0x7f) else 1
        fun integer(): BigInteger {
            require(der[at++].toInt() == 0x02)
            val length = der[at++].toInt()
            val value = BigInteger(1, der.copyOfRange(at, at + length))
            at += length
            return value
        }
        return fixed32(integer()) + fixed32(integer())
    }

    private fun fixed32(value: BigInteger): ByteArray {
        val bytes = value.toByteArray()
        val trimmed = if (bytes.size > 32) bytes.copyOfRange(bytes.size - 32, bytes.size) else bytes
        return ByteArray(32 - trimmed.size) + trimmed
    }

    private fun keyPair(): Pair<PrivateKey, ECPublicKey> {
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        if (!store.containsAlias(ALIAS)) {
            val generator =
                KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore")
            generator.initialize(
                KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_SIGN)
                    .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
                    .setDigests(KeyProperties.DIGEST_SHA256)
                    .build()
            )
            generator.generateKeyPair()
        }
        val entry = store.getEntry(ALIAS, null) as KeyStore.PrivateKeyEntry
        return entry.privateKey to (entry.certificate.publicKey as ECPublicKey)
    }
}
