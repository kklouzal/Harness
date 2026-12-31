import { createContext } from 'react'
import type { ThemeController } from './theme.ts'

/** The page's ThemeController; null only where no controller was created (isolated component renders). */
export const ThemeContext = createContext<ThemeController | null>(null)
