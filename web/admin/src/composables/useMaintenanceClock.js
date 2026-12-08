import { createSharedComposable, useTimestamp } from '@vueuse/core'

// One timer for all maintenance controls, disposed with the last subscriber.
export const useMaintenanceClock = createSharedComposable(() => useTimestamp({ interval: 1000 }))
