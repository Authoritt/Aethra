"use client";

import { useEffect, useState } from "react";
import { useTranslations } from "next-intl";
import { StatusPill, type StatusPillVariant } from "@/components/ui/status-pill";

/**
 * Status pill para Monitor (F6): Up/Down/Degraded/Unknown + Disabled + Stale.
 *
 * Stale no es un status más: se muestra en su lugar, conservando el último observado, cuando la
 * observación caducó. El servidor decide la frescura (deriva del intervalo del monitor); aquí solo
 * se deja caducar una página abierta, contando segundos restantes y no comparando relojes.
 */
const VARIANTS: Record<string, StatusPillVariant> = {
  up: "success",
  down: "destructive",
  degraded: "warning",
  unknown: "muted",
  disabled: "muted",
};

const KEYS = ["up", "down", "degraded", "unknown", "disabled"] as const;

export interface MonitorObservation {
  lastCheckedAt: string | null;
  staleInSec: number | null;
}

export interface MonitorStatusPillProps {
  status: string;
  enabled?: boolean;
  /** Omitir para una muestra histórica: un check pasado no caduca. */
  observation?: MonitorObservation;
  className?: string;
}

export function MonitorStatusPill({
  status,
  enabled = true,
  observation,
  className,
}: MonitorStatusPillProps) {
  const t = useTranslations("status.monitor");
  const stale = useIsStale(observation);
  if (!enabled) {
    return (
      <StatusPill variant="muted" className={className}>
        {t("disabled")}
      </StatusPill>
    );
  }
  const key = status.toLowerCase();
  const variant = VARIANTS[key] ?? ("info" as StatusPillVariant);
  const label = (KEYS as readonly string[]).includes(key)
    ? t(key as (typeof KEYS)[number])
    : status;
  if (stale) {
    return (
      <StatusPill
        variant="info"
        className={className}
        title={t("stale_hint")}
      >
        {t("stale", { last: label })}
      </StatusPill>
    );
  }
  return (
    <StatusPill variant={variant} className={className}>
      {label}
    </StatusPill>
  );
}

function useIsStale(observation: MonitorObservation | undefined): boolean {
  const lastCheckedAt = observation?.lastCheckedAt ?? null;
  const staleInSec = observation?.staleInSec ?? null;
  const [expired, setExpired] = useState<string | null>(null);

  useEffect(() => {
    if (lastCheckedAt === null || staleInSec === null) return;
    const timer = setTimeout(
      () => setExpired(lastCheckedAt),
      staleInSec * 1000,
    );
    return () => clearTimeout(timer);
  }, [lastCheckedAt, staleInSec]);

  if (lastCheckedAt === null || staleInSec === null) return false;
  return staleInSec <= 0 || expired === lastCheckedAt;
}
