package com.screenlink.android.session

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 已配对电脑的编解码。
 *
 * 为什么值得单测：这份数据在 prefs 里，一旦写坏 / 读坏，
 * 症状是"每次连都要重输配对码"（用户会以为是网络问题），很难查。
 */
class PairedPeersCodecTest {

    private fun peer(id: String, key: String, name: String = "", addr: String = "", at: Long = 1L) =
        PairedPeer(deviceIdHex = id, keyHex = key, name = name, address = addr, pairedAt = at)

    private val idA = "112233445566778899aabbccddeeff00"
    private val idB = "ffeeddccbbaa99887766554433221100"
    private val keyA = "a".repeat(64)
    private val keyB = "b".repeat(64)

    @Test
    fun roundTrip() {
        val list = listOf(
            peer(idA, keyA, "台式机", "192.168.1.5:5000", 111L),
            peer(idB, keyB, "Laptop", "10.0.0.7:5000", 222L),
        )
        val back = PairedPeersCodec.decode(PairedPeersCodec.encode(list))
        assertEquals(2, back.size)
        assertEquals("台式机", back[0].name)
        assertEquals("192.168.1.5:5000", back[0].address)
        assertEquals(111L, back[0].pairedAt)
        assertEquals(keyB, back[1].keyHex)
    }

    @Test
    fun emptyListEncodesToEmptyString() {
        assertEquals("", PairedPeersCodec.encode(emptyList()))
        assertTrue(PairedPeersCodec.decode("").isEmpty())
        assertTrue(PairedPeersCodec.decode(null).isEmpty())
    }

    @Test
    fun namesWithTabsAndNewlinesSurvive() {
        // 电脑名字是**对端报的**，不可信 —— 里面可能有制表符/换行（日志伪造同理）
        val nasty = "a\tb\nc\\d\re"
        val back = PairedPeersCodec.decode(
            PairedPeersCodec.encode(listOf(peer(idA, keyA, nasty, "host:1", 5L)))
        )
        assertEquals(1, back.size)
        assertEquals(nasty, back[0].name)
        assertEquals("host:1", back[0].address)
    }

    @Test
    fun badLinesAreSkippedNotFatal() {
        // prefs 可能被旧版本写过、也可能被截断 —— 一条脏记录不该让整台平板连不上
        val good = PairedPeersCodec.encode(listOf(peer(idA, keyA)))
        val text = "garbage\n" + good + "\nshort\tkey\n" + "zz" + "\t" + "a".repeat(64) + "\n"
        val back = PairedPeersCodec.decode(text)
        assertEquals(1, back.size)
        assertEquals(idA, back[0].deviceIdHex)
    }

    @Test
    fun wrongLengthIdsAndKeysRejected() {
        // deviceId 必须 32 位十六进制、key 必须 64 位
        val text = "1122\taaaa\n" + idA + "\t" + "a".repeat(63) + "\n"
        assertTrue(PairedPeersCodec.decode(text).isEmpty())
    }

    @Test
    fun findIsCaseInsensitive() {
        val list = listOf(peer(idA, keyA))
        assertEquals(idA, PairedPeersCodec.find(list, idA.uppercase())?.deviceIdHex)
        assertNull(PairedPeersCodec.find(list, idB))
    }

    @Test
    fun upsertReplacesSameDeviceAndMovesToFront() {
        // 换了新配对码 → 同一个 deviceId 要**换成新密钥**，不能留两条
        val old = listOf(peer(idB, keyB), peer(idA, keyA))
        val fresh = peer(idA, keyB, name = "重配过")
        val out = PairedPeersCodec.upsert(old, fresh)
        assertEquals(2, out.size)
        assertEquals(idA, out[0].deviceIdHex)
        assertEquals(keyB, out[0].keyHex)
        assertEquals("重配过", out[0].name)
    }

    @Test
    fun upsertRespectsMaxPeers() {
        val many = (1..PairedPeersCodec.MAX_PEERS).map {
            val id = String.format("%032x", it)
            peer(id, keyA)
        }
        val withNew = PairedPeersCodec.upsert(many, peer(idB, keyB))
        assertEquals(PairedPeersCodec.MAX_PEERS, withNew.size)
        assertEquals("新配对的必须还在", idB, withNew[0].deviceIdHex)
    }

    @Test
    fun removeDropsOnlyThatDevice() {
        val list = listOf(peer(idA, keyA), peer(idB, keyB))
        val left = PairedPeersCodec.remove(list, idA.uppercase())
        assertEquals(1, left.size)
        assertEquals(idB, left[0].deviceIdHex)
    }

    @Test
    fun displayFallsBackFromNameToAddressToId() {
        assertEquals("PC", peer(idA, keyA, name = "PC").display())
        assertEquals("1.2.3.4:5000", peer(idA, keyA, addr = "1.2.3.4:5000").display())
        assertEquals(idA.take(8), peer(idA, keyA).display())
    }

    @Test
    fun lowercasesOnDecode() {
        // 统一小写，免得 find/remove 因为大小写对不上而"删不掉"
        val text = idA.uppercase() + "\t" + keyA.uppercase() + "\n"
        val back = PairedPeersCodec.decode(text)
        assertEquals(1, back.size)
        assertEquals(idA, back[0].deviceIdHex)
        assertEquals(keyA, back[0].keyHex)
    }
}
