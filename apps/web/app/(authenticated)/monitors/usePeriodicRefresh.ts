"use client";

import { useEffect } from "react";
import { useRouter } from "next/navigation";

/**
 * Below the smallest margin a healthy monitor can have left (interval 30s + timeout 1s), so an open
 * page picks up the next check before the previous one goes stale.
 */
const REFRESH_MS = 20_000;

/**
 * The hub only announces status CHANGES: a monitor that stays Up sends nothing, so without polling an
 * open page could not tell a steady monitor from one that nobody is checking.
 */
export function usePeriodicRefresh() {
  const router = useRouter();
  useEffect(() => {
    const refresh = () => {
      if (document.visibilityState === "visible") router.refresh();
    };
    const timer = setInterval(refresh, REFRESH_MS);
    document.addEventListener("visibilitychange", refresh);
    return () => {
      clearInterval(timer);
      document.removeEventListener("visibilitychange", refresh);
    };
  }, [router]);
}
