package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.audio.ScreenModeCoordinator
import io.github.serina765p.hibiki.protocol.AudioMode
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Pure state machine that switches to Music while the screen is off (see ScreenModeCoordinator). */
class ScreenModeCoordinatorTest {
    @Test
    fun balancedSessionSwitchesToMusicWhenScreenOffAndRestoresOnScreenOn() {
        val coordinator = ScreenModeCoordinator()
        assertEquals(AudioMode.MUSIC, coordinator.onScreenOff(AudioMode.BALANCED, switchPending = false, enabled = true))
        assertTrue(coordinator.isActive)
        assertEquals(AudioMode.BALANCED, coordinator.original)

        assertEquals(AudioMode.BALANCED, coordinator.onScreenOn(AudioMode.MUSIC, switchPending = false))
        assertFalse(coordinator.isActive)
        assertNull(coordinator.original)
    }

    @Test
    fun lowLatencySessionAlsoSwitches() {
        val coordinator = ScreenModeCoordinator()
        assertEquals(AudioMode.MUSIC, coordinator.onScreenOff(AudioMode.LOW, switchPending = false, enabled = true))
        assertEquals(AudioMode.LOW, coordinator.onScreenOn(AudioMode.MUSIC, switchPending = false))
        assertFalse(coordinator.isActive)
    }

    @Test
    fun alreadyMusicDoesNothing() {
        val coordinator = ScreenModeCoordinator()
        assertNull(coordinator.onScreenOff(AudioMode.MUSIC, switchPending = false, enabled = true))
        assertFalse(coordinator.isActive)
        assertNull(coordinator.onScreenOn(AudioMode.MUSIC, switchPending = false))
    }

    @Test
    fun disabledFeatureDoesNothing() {
        val coordinator = ScreenModeCoordinator()
        assertNull(coordinator.onScreenOff(AudioMode.BALANCED, switchPending = false, enabled = false))
        assertFalse(coordinator.isActive)
        // Even if it had been switched earlier, screen-on still restores the user's mode.
        assertEquals(AudioMode.MUSIC, coordinator.onScreenOff(AudioMode.BALANCED, switchPending = false, enabled = true))
        assertEquals(AudioMode.BALANCED, coordinator.onScreenOn(AudioMode.MUSIC, switchPending = false))
    }

    @Test
    fun switchInFlightIsNotDuplicated() {
        val coordinator = ScreenModeCoordinator()
        assertNull(coordinator.onScreenOff(AudioMode.BALANCED, switchPending = true, enabled = true))
        assertFalse(coordinator.isActive)
    }

    @Test
    fun screenOnWhileSwitchPendingKeepsStateForTheRetry() {
        val coordinator = ScreenModeCoordinator()
        assertEquals(AudioMode.MUSIC, coordinator.onScreenOff(AudioMode.BALANCED, switchPending = false, enabled = true))
        // Screen on arrives while the setMode/modeChanged exchange is still running.
        assertNull(coordinator.onScreenOn(AudioMode.BALANCED, switchPending = true))
        assertTrue(coordinator.isActive)
        // The runtime retries after the pending switch settles.
        assertEquals(AudioMode.BALANCED, coordinator.onScreenOn(AudioMode.MUSIC, switchPending = false))
        assertFalse(coordinator.isActive)
    }

    @Test
    fun userOrPcModeChangeWhileLockedIsNotOverridden() {
        val coordinator = ScreenModeCoordinator()
        assertEquals(AudioMode.MUSIC, coordinator.onScreenOff(AudioMode.BALANCED, switchPending = false, enabled = true))
        // PC/user switched to Low while the screen was locked.
        assertNull(coordinator.onScreenOn(AudioMode.LOW, switchPending = false))
        assertFalse(coordinator.isActive)
        assertNull(coordinator.original)
    }

    @Test
    fun secondScreenOffAfterRestoreWorksAgain() {
        val coordinator = ScreenModeCoordinator()
        assertEquals(AudioMode.MUSIC, coordinator.onScreenOff(AudioMode.BALANCED, switchPending = false, enabled = true))
        assertEquals(AudioMode.BALANCED, coordinator.onScreenOn(AudioMode.MUSIC, switchPending = false))
        assertEquals(AudioMode.MUSIC, coordinator.onScreenOff(AudioMode.BALANCED, switchPending = false, enabled = true))
        assertEquals(AudioMode.BALANCED, coordinator.onScreenOn(AudioMode.MUSIC, switchPending = false))
        assertFalse(coordinator.isActive)
    }

    @Test
    fun failedSwitchRequestRollsBack() {
        val coordinator = ScreenModeCoordinator()
        assertEquals(AudioMode.MUSIC, coordinator.onScreenOff(AudioMode.BALANCED, switchPending = false, enabled = true))
        coordinator.cancelPending()
        assertFalse(coordinator.isActive)
        assertNull(coordinator.onScreenOn(AudioMode.BALANCED, switchPending = false))
    }

    @Test
    fun sessionEndWhileActiveRestoresThePersistedMode() {
        val coordinator = ScreenModeCoordinator()
        assertEquals(AudioMode.MUSIC, coordinator.onScreenOff(AudioMode.BALANCED, switchPending = false, enabled = true))
        assertEquals(AudioMode.BALANCED, coordinator.onSessionEnded())
        assertFalse(coordinator.isActive)
        assertNull(coordinator.onSessionEnded())
    }
}
