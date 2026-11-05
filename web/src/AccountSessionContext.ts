import { createContext, useContext } from 'react'
import type { AccountSession, AccountSessionController } from './accountSession.ts'

export type AccountSessionValue = Readonly<{ session: AccountSession; controller: AccountSessionController }>

export const AccountSessionContext = createContext<AccountSessionValue | null>(null)

/** The signed-in account. Only the session boundary mounts components that use this. */
export function useAccountSession(): AccountSessionValue {
  const value = useContext(AccountSessionContext)
  if (!value) throw new Error('This view requires a signed-in account session.')
  return value
}

export const useIsAdministrator = (): boolean => useAccountSession().session.user.role === 'Administrator'
