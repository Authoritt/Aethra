import {
  MonitorStatusPill as DomainPill,
  type MonitorObservation,
} from "@/components/aethra/monitor-status-pill";
import type { MonitorStatus } from "@/lib/types";

export function MonitorStatusPill({
  status,
  disabled,
  observation,
  className,
}: {
  status: MonitorStatus;
  disabled?: boolean;
  observation?: MonitorObservation;
  className?: string;
}) {
  return (
    <DomainPill
      status={String(status)}
      enabled={!disabled}
      observation={observation}
      className={className}
    />
  );
}
