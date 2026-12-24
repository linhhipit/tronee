import { useEffect } from 'react';
import { useSearchParams } from 'react-router';
import { AdminMfaPage } from '../features/access/AdminMfaPage';
import { resumeNavigationIntent } from '../shell/navigationIntent';
import { useWebShell } from '../shell/WebShell';

// An Admin who opened a page before sign-in comes here first. MFA then leads to
// that page.
export function AdminMfaRoute() {
  const { client, intent } = useWebShell();
  const [search] = useSearchParams();
  const returnTo = search.get('returnTo');
  const signedIn = client !== null;
  // Signing in again leads here without the address.
  useEffect(() => {
    if (!signedIn) intent.remember(returnTo);
  }, [intent, returnTo, signedIn]);
  return (
    <AdminMfaPage
      keptPath={() => {
        const kept = resumeNavigationIntent(
          intent.read(),
          client?.accountId ?? null,
        );
        return kept.status === 'checking' ? kept.path : null;
      }}
    />
  );
}
