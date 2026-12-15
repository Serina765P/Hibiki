package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.protocol.SequenceMath
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.TreeMap

/** Wrap-aware unsigned 32-bit sequence arithmetic used by the jitter buffer and reorder map. */
class SequenceMathTest {
    @Test
    fun nextAndAddWrapAt32Bits() {
        assertEquals(1L, SequenceMath.next(0L))
        assertEquals(0xFFFFFFFFL, SequenceMath.next(0xFFFFFFFEL))
        assertEquals(0L, SequenceMath.next(0xFFFFFFFFL))
        assertEquals(5L, SequenceMath.add(0xFFFFFFFEL, 7))
        assertEquals(0xFFFFFFFEL, SequenceMath.add(5L, -7))
        assertEquals(0L, SequenceMath.add(0xFFFFFFFFL, 1))
        assertEquals(0xFFFFFFFFL, SequenceMath.add(0L, -1))
        assertTrue(SequenceMath.isValid(0L))
        assertTrue(SequenceMath.isValid(0xFFFFFFFFL))
        assertFalse(SequenceMath.isValid(-1L))
        assertFalse(SequenceMath.isValid(0x1_0000_0000L))
    }

    @Test
    fun diffIsSignedAndWrapAware() {
        assertEquals(0, SequenceMath.diff(7L, 7L))
        assertEquals(1, SequenceMath.diff(8L, 7L))
        assertEquals(-1, SequenceMath.diff(7L, 8L))
        assertEquals(1, SequenceMath.diff(0L, 0xFFFFFFFFL))
        assertEquals(-1, SequenceMath.diff(0xFFFFFFFFL, 0L))
        assertEquals(3, SequenceMath.diff(2L, 0xFFFFFFFFL))
        assertEquals(-3, SequenceMath.diff(0xFFFFFFFFL, 2L))
        assertEquals(5, SequenceMath.diff(0x00000004L, 0xFFFFFFFFL))
        assertEquals(-5, SequenceMath.diff(0xFFFFFFFFL, 0x00000004L))
        // Half the sequence space: 0x80000000 is the most negative signed distance.
        assertEquals(Int.MIN_VALUE, SequenceMath.diff(0L, 0x80000000L))
        assertEquals(Int.MAX_VALUE, SequenceMath.diff(0x7FFFFFFFL, 0L))
    }

    @Test
    fun isBeforeAndIsAfter() {
        assertTrue(SequenceMath.isBefore(3L, 4L))
        assertFalse(SequenceMath.isBefore(4L, 4L))
        assertTrue(SequenceMath.isBefore(0xFFFFFFFFL, 0L))
        assertFalse(SequenceMath.isBefore(0L, 0xFFFFFFFFL))
        assertTrue(SequenceMath.isAfter(0L, 0xFFFFFFFFL))
        assertTrue(SequenceMath.isAfter(2L, 0xFFFFFFFEL))
    }

    @Test
    fun comparatorOrdersASmallWrapWindowChronologically() {
        val map = TreeMap<Long, String>(SequenceMath.comparator())
        map[0L] = "zero"
        map[0xFFFFFFFFL] = "minus-one"
        map[0xFFFFFFFEL] = "minus-two"
        map[1L] = "one"
        map[2L] = "two"
        assertEquals(
            listOf(0xFFFFFFFEL, 0xFFFFFFFFL, 0L, 1L, 2L),
            map.keys.toList(),
        )
        assertEquals("minus-two", map.firstEntry().value)
        assertEquals("two", map.lastEntry().value)
        assertEquals(0L, map.floorKey(0L))
        assertEquals(0L, map.ceilingKey(0L))
        assertEquals(0xFFFFFFFFL, map.ceilingKey(0xFFFFFFFFL))
        // Wrap-aware neighbours: the predecessor of 0 is 0xFFFFFFFF, its successor is 1.
        assertEquals(0xFFFFFFFFL, map.lowerKey(0L))
        assertEquals(0L, map.higherKey(0xFFFFFFFFL))
    }
}
